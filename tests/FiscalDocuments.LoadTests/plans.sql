\pset pager off
\pset format aligned

BEGIN READ ONLY;
SET LOCAL plan_cache_mode = force_generic_plan;

SELECT id AS plan_document_id
FROM fiscal_documents
ORDER BY id
LIMIT 1
\gset

PREPARE document_by_id(uuid) AS
SELECT id, document_type, issuer_tax_id, recipient_tax_id, state_code,
       issued_at_utc_ticks, issued_at_offset_minutes, total_amount, description,
       created_at_utc_ticks, updated_at_utc_ticks, version
FROM fiscal_documents
WHERE id = $1;

EXPLAIN (ANALYZE, BUFFERS)
EXECUTE document_by_id(:'plan_document_id');

PREPARE document_page(integer, integer) AS
SELECT id, document_type, issuer_tax_id, recipient_tax_id, state_code,
       issued_at_utc_ticks, issued_at_offset_minutes, total_amount
FROM fiscal_documents
ORDER BY issued_at_utc_ticks DESC, id ASC
LIMIT $1 OFFSET $2;

EXPLAIN (ANALYZE, BUFFERS) EXECUTE document_page(20, 0);
EXPLAIN (ANALYZE, BUFFERS) EXECUTE document_page(20, 900);
EXPLAIN (ANALYZE, BUFFERS) EXECUTE document_page(100, 0);

PREPARE documents_by_date(bigint, bigint) AS
SELECT id, document_type, issuer_tax_id, recipient_tax_id, state_code,
       issued_at_utc_ticks, issued_at_offset_minutes, total_amount
FROM fiscal_documents
WHERE issued_at_utc_ticks >= $1 AND issued_at_utc_ticks < $2
ORDER BY issued_at_utc_ticks DESC, id ASC
LIMIT 100;

EXPLAIN (ANALYZE, BUFFERS)
EXECUTE documents_by_date(
    638713728000000000,
    638714592000000000
);

PREPARE documents_by_tax_id(text) AS
SELECT id, document_type, issuer_tax_id, recipient_tax_id, state_code,
       issued_at_utc_ticks, issued_at_offset_minutes, total_amount
FROM fiscal_documents
WHERE issuer_tax_id = $1 OR recipient_tax_id = $1
ORDER BY issued_at_utc_ticks DESC, id ASC
LIMIT 100;

EXPLAIN (ANALYZE, BUFFERS) EXECUTE documents_by_tax_id('LOAD-ISSUER-01');

PREPARE documents_by_state(text) AS
SELECT id, document_type, issuer_tax_id, recipient_tax_id, state_code,
       issued_at_utc_ticks, issued_at_offset_minutes, total_amount
FROM fiscal_documents
WHERE state_code = $1
ORDER BY issued_at_utc_ticks DESC, id ASC
LIMIT 100;

EXPLAIN (ANALYZE, BUFFERS) EXECUTE documents_by_state('SP');

PREPARE documents_by_type(integer) AS
SELECT id, document_type, issuer_tax_id, recipient_tax_id, state_code,
       issued_at_utc_ticks, issued_at_offset_minutes, total_amount
FROM fiscal_documents
WHERE document_type = $1
ORDER BY issued_at_utc_ticks DESC, id ASC
LIMIT 100;

EXPLAIN (ANALYZE, BUFFERS) EXECUTE documents_by_type(1);

PREPARE documents_combined(bigint, bigint, text, text, integer) AS
SELECT id, document_type, issuer_tax_id, recipient_tax_id, state_code,
       issued_at_utc_ticks, issued_at_offset_minutes, total_amount
FROM fiscal_documents
WHERE issued_at_utc_ticks >= $1
  AND issued_at_utc_ticks < $2
  AND (issuer_tax_id = $3 OR recipient_tax_id = $3)
  AND state_code = $4
  AND document_type = $5
ORDER BY issued_at_utc_ticks DESC, id ASC
LIMIT 100;

EXPLAIN (ANALYZE, BUFFERS)
EXECUTE documents_combined(
    638713728000000000,
    638714592000000000,
    'LOAD-ISSUER-01',
    'SP',
    1
);

PREPARE document_count AS
SELECT count(*) FROM fiscal_documents;

EXPLAIN (ANALYZE, BUFFERS) EXECUTE document_count;

ROLLBACK;

EXPLAIN (VERBOSE)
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
    lease_id = '00000000-0000-0000-0000-000000000001'::uuid,
    lease_expires_at_utc_ticks = reservation_clock.now_ticks + 300000000,
    next_attempt_utc_ticks = reservation_clock.now_ticks + 300000000
FROM candidate, reservation_clock
WHERE message.event_id = candidate.event_id
  AND reservation_clock.now_ticks <= 3155378975999999999 - 300000000
RETURNING message.event_id;
