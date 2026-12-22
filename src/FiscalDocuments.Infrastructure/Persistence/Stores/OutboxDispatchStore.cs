using System.Data;
using FiscalDocuments.Application.Abstractions.Outbox;
using FiscalDocuments.Infrastructure.Persistence.Mapping;
using FiscalDocuments.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace FiscalDocuments.Infrastructure.Persistence.Stores;

public sealed class OutboxDispatchStore(FiscalDocumentsDbContext context) : IOutboxDispatchStore
{
    private const long MaximumDateTimeTicks = 3_155_378_975_999_999_999;
    private const long UnixEpochDateTimeTicks = 621_355_968_000_000_000;
    private readonly FiscalDocumentsDbContext context = context ?? throw new ArgumentNullException(nameof(context));

    public async Task<OutboxDispatchLease?> ReserveNextAsync(
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (leaseDuration <= TimeSpan.Zero
            || leaseDuration.Ticks > MaximumDateTimeTicks - UnixEpochDateTimeTicks)
        {
            throw new ArgumentOutOfRangeException(nameof(leaseDuration));
        }

        StoreContextGuard.EnsureIndependentWrite(context);
        var leaseId = Guid.NewGuid();
        return await WithConnectionAsync(async connection =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                WITH eligibility_clock AS MATERIALIZED (
                    SELECT (621355968000000000::bigint
                        + (EXTRACT(EPOCH FROM clock_timestamp()) * 10000000)::bigint) AS now_ticks
                ),
                candidate AS MATERIALIZED (
                    SELECT message.event_id
                    FROM outbox_messages AS message
                    CROSS JOIN eligibility_clock
                    WHERE message.processed_at_utc_ticks IS NULL
                        AND message.terminal_at_utc_ticks IS NULL
                        AND message.next_attempt_utc_ticks <= eligibility_clock.now_ticks
                    ORDER BY message.next_attempt_utc_ticks, message.occurred_at_utc_ticks, message.event_id
                    LIMIT 1
                    FOR UPDATE OF message SKIP LOCKED
                ),
                reservation_clock AS MATERIALIZED (
                    SELECT (621355968000000000::bigint
                        + (EXTRACT(EPOCH FROM clock_timestamp()) * 10000000)::bigint) AS now_ticks
                    FROM candidate
                )
                UPDATE outbox_messages AS message
                SET attempt_count = CASE
                        WHEN message.attempt_count < 2147483647 THEN message.attempt_count + 1
                        ELSE message.attempt_count
                    END,
                    lease_id = @lease_id,
                    lease_expires_at_utc_ticks = reservation_clock.now_ticks + @lease_duration_ticks,
                    next_attempt_utc_ticks = reservation_clock.now_ticks + @lease_duration_ticks
                FROM candidate, reservation_clock
                WHERE message.event_id = candidate.event_id
                    AND reservation_clock.now_ticks <= 3155378975999999999 - @lease_duration_ticks
                RETURNING message.event_id, message.document_id, message.event_type, message.event_version,
                    message.occurred_at_utc_ticks, message.payload, message.attempt_count,
                    message.processed_at_utc_ticks, message.next_attempt_utc_ticks, message.lease_id,
                    message.lease_expires_at_utc_ticks, message.last_failure_code, message.terminal_at_utc_ticks
                """;
            command.Parameters.Add(new NpgsqlParameter<Guid>("lease_id", NpgsqlDbType.Uuid) { TypedValue = leaseId });
            command.Parameters.Add(new NpgsqlParameter<long>("lease_duration_ticks", NpgsqlDbType.Bigint)
            {
                TypedValue = leaseDuration.Ticks
            });

            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            var record = new OutboxMessageRecord
            {
                EventId = reader.GetGuid(0),
                DocumentId = reader.GetGuid(1),
                EventType = reader.GetString(2),
                EventVersion = reader.GetInt32(3),
                OccurredAtUtcTicks = reader.GetInt64(4),
                Payload = reader.GetString(5),
                AttemptCount = reader.GetInt32(6),
                ProcessedAtUtcTicks = NullableInt64(reader, 7),
                NextAttemptUtcTicks = NullableInt64(reader, 8),
                LeaseId = reader.IsDBNull(9) ? null : reader.GetGuid(9),
                LeaseExpiresAtUtcTicks = NullableInt64(reader, 10),
                LastFailureCode = reader.IsDBNull(11) ? null : reader.GetInt16(11),
                TerminalAtUtcTicks = NullableInt64(reader, 12)
            };
            if (record.LeaseId != leaseId
                || record.LeaseExpiresAtUtcTicks is not { } expiration
                || expiration > MaximumDateTimeTicks)
            {
                throw new InvalidOperationException("The Outbox reservation returned an invalid state.");
            }

            return OutboxMessageMapper.ToLease(
                record, leaseId, new DateTimeOffset(expiration, TimeSpan.Zero));
        }, cancellationToken);
    }

    public async Task<bool> IsLeaseActiveAsync(
        Guid eventId,
        Guid leaseId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await WithConnectionAsync(async connection =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                WITH database_clock AS MATERIALIZED (
                    SELECT (621355968000000000::bigint
                        + (EXTRACT(EPOCH FROM clock_timestamp()) * 10000000)::bigint) AS now_ticks
                )
                SELECT EXISTS (
                    SELECT 1
                    FROM outbox_messages AS message
                    CROSS JOIN database_clock
                    WHERE message.event_id = @event_id
                        AND message.lease_id = @lease_id
                        AND message.lease_expires_at_utc_ticks > database_clock.now_ticks
                        AND message.processed_at_utc_ticks IS NULL
                        AND message.terminal_at_utc_ticks IS NULL
                )
                """;
            command.Parameters.Add(new NpgsqlParameter<Guid>("event_id", NpgsqlDbType.Uuid) { TypedValue = eventId });
            command.Parameters.Add(new NpgsqlParameter<Guid>("lease_id", NpgsqlDbType.Uuid) { TypedValue = leaseId });
            return (bool)(await command.ExecuteScalarAsync(cancellationToken) ?? false);
        }, cancellationToken);
    }

    public async Task<bool> MarkPublishedAsync(
        OutboxDispatchLease lease,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lease);
        cancellationToken.ThrowIfCancellationRequested();
        StoreContextGuard.EnsureIndependentWrite(context);
        var updated = await ExecuteFencedUpdateAsync(lease, """
            WITH owned_reservation AS MATERIALIZED (
                SELECT message.event_id
                FROM outbox_messages AS message
                WHERE message.event_id = @event_id
                    AND message.lease_id = @lease_id
                    AND message.processed_at_utc_ticks IS NULL
                    AND message.terminal_at_utc_ticks IS NULL
                FOR UPDATE OF message SKIP LOCKED
            ),
            database_clock AS MATERIALIZED (
                SELECT (621355968000000000::bigint
                    + (EXTRACT(EPOCH FROM clock_timestamp()) * 10000000)::bigint) AS now_ticks
                FROM owned_reservation
            )
            UPDATE outbox_messages AS message
            SET processed_at_utc_ticks = database_clock.now_ticks,
                lease_id = NULL,
                lease_expires_at_utc_ticks = NULL,
                next_attempt_utc_ticks = NULL
            FROM owned_reservation, database_clock
            WHERE message.event_id = owned_reservation.event_id
                AND message.lease_id = @lease_id
                AND message.lease_expires_at_utc_ticks > database_clock.now_ticks
                AND message.processed_at_utc_ticks IS NULL
                AND message.terminal_at_utc_ticks IS NULL
            RETURNING message.event_id
            """, null, cancellationToken);
        return updated is not null;
    }

    public async Task<OutboxRetryUpdateResult> ScheduleRetryAsync(
        OutboxDispatchLease lease,
        OutboxFailureCode failureCode,
        TimeSpan delay,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lease);
        cancellationToken.ThrowIfCancellationRequested();
        if (delay <= TimeSpan.Zero || !Enum.IsDefined(failureCode))
        {
            throw new ArgumentOutOfRangeException(nameof(delay));
        }

        StoreContextGuard.EnsureIndependentWrite(context);
        var nextAttemptTicks = await ExecuteFencedUpdateAsync(lease, """
            WITH owned_reservation AS MATERIALIZED (
                SELECT message.event_id
                FROM outbox_messages AS message
                WHERE message.event_id = @event_id
                    AND message.lease_id = @lease_id
                    AND message.processed_at_utc_ticks IS NULL
                    AND message.terminal_at_utc_ticks IS NULL
                FOR UPDATE OF message SKIP LOCKED
            ),
            database_clock AS MATERIALIZED (
                SELECT (621355968000000000::bigint
                    + (EXTRACT(EPOCH FROM clock_timestamp()) * 10000000)::bigint) AS now_ticks
                FROM owned_reservation
            )
            UPDATE outbox_messages AS message
            SET last_failure_code = @failure_code,
                next_attempt_utc_ticks = database_clock.now_ticks + @delay_ticks,
                lease_id = NULL,
                lease_expires_at_utc_ticks = NULL
            FROM owned_reservation, database_clock
            WHERE message.event_id = owned_reservation.event_id
                AND message.lease_id = @lease_id
                AND message.lease_expires_at_utc_ticks > database_clock.now_ticks
                AND message.processed_at_utc_ticks IS NULL
                AND message.terminal_at_utc_ticks IS NULL
                AND database_clock.now_ticks <= 3155378975999999999 - @delay_ticks
            RETURNING message.next_attempt_utc_ticks
            """, (short)failureCode, cancellationToken, delay.Ticks);

        return nextAttemptTicks is not long ticks
            ? new OutboxRetryUpdateResult(false, null)
            : new OutboxRetryUpdateResult(true, new DateTimeOffset(ticks, TimeSpan.Zero));
    }

    public async Task<bool> MarkTerminalAsync(
        OutboxDispatchLease lease,
        OutboxFailureCode failureCode,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lease);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(failureCode)
            || failureCode is not (OutboxFailureCode.InvalidPayload
                or OutboxFailureCode.UnsupportedEventType
                or OutboxFailureCode.UnsupportedEventVersion
                or OutboxFailureCode.MetadataMismatch))
        {
            throw new ArgumentOutOfRangeException(nameof(failureCode));
        }

        StoreContextGuard.EnsureIndependentWrite(context);
        var updated = await ExecuteFencedUpdateAsync(lease, """
            WITH owned_reservation AS MATERIALIZED (
                SELECT message.event_id
                FROM outbox_messages AS message
                WHERE message.event_id = @event_id
                    AND message.lease_id = @lease_id
                    AND message.processed_at_utc_ticks IS NULL
                    AND message.terminal_at_utc_ticks IS NULL
                FOR UPDATE OF message SKIP LOCKED
            ),
            database_clock AS MATERIALIZED (
                SELECT (621355968000000000::bigint
                    + (EXTRACT(EPOCH FROM clock_timestamp()) * 10000000)::bigint) AS now_ticks
                FROM owned_reservation
            )
            UPDATE outbox_messages AS message
            SET last_failure_code = @failure_code,
                terminal_at_utc_ticks = database_clock.now_ticks,
                next_attempt_utc_ticks = NULL,
                lease_id = NULL,
                lease_expires_at_utc_ticks = NULL
            FROM owned_reservation, database_clock
            WHERE message.event_id = owned_reservation.event_id
                AND message.lease_id = @lease_id
                AND message.lease_expires_at_utc_ticks > database_clock.now_ticks
                AND message.processed_at_utc_ticks IS NULL
                AND message.terminal_at_utc_ticks IS NULL
            RETURNING message.event_id
            """, (short)failureCode, cancellationToken);
        return updated is not null;
    }

    private async Task<T> WithConnectionAsync<T>(
        Func<NpgsqlConnection, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        await context.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            return await operation((NpgsqlConnection)context.Database.GetDbConnection());
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    private async Task<object?> ExecuteFencedUpdateAsync(
        OutboxDispatchLease lease,
        string sql,
        short? failureCode,
        CancellationToken cancellationToken,
        long? delayTicks = null)
    {
        return await WithConnectionAsync(async connection =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.Add(new NpgsqlParameter<Guid>("event_id", NpgsqlDbType.Uuid)
            {
                TypedValue = lease.EventId
            });
            command.Parameters.Add(new NpgsqlParameter<Guid>("lease_id", NpgsqlDbType.Uuid)
            {
                TypedValue = lease.LeaseId
            });
            if (failureCode is { } code)
            {
                command.Parameters.Add(new NpgsqlParameter<short>("failure_code", NpgsqlDbType.Smallint)
                {
                    TypedValue = code
                });
            }
            if (delayTicks is { } ticks)
            {
                command.Parameters.Add(new NpgsqlParameter<long>("delay_ticks", NpgsqlDbType.Bigint)
                {
                    TypedValue = ticks
                });
            }

            return await command.ExecuteScalarAsync(cancellationToken);
        }, cancellationToken);
    }

    private static long? NullableInt64(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);
}
