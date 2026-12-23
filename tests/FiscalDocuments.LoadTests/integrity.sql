\pset pager off
\pset format aligned

SELECT
    (SELECT count(*) FROM fiscal_documents) AS documents,
    (SELECT count(*) FROM fiscal_document_contents) AS original_contents,
    (SELECT count(*) FROM outbox_messages) AS outbox_events,
    (SELECT count(*) FROM outbox_messages WHERE processed_at_utc_ticks IS NOT NULL) AS published_events,
    (SELECT count(*) FROM outbox_messages
        WHERE processed_at_utc_ticks IS NULL AND terminal_at_utc_ticks IS NULL) AS pending_events,
    (SELECT count(*) FROM outbox_messages WHERE terminal_at_utc_ticks IS NOT NULL) AS terminal_events,
    (SELECT count(*) FROM fiscal_document_inbox) AS inbox_events,
    (SELECT count(*) FROM fiscal_document_summaries) AS summaries;

SELECT count(*) AS documents_missing_original_content
FROM fiscal_documents AS document
WHERE NOT EXISTS (
    SELECT 1
    FROM fiscal_document_contents AS content
    WHERE content.document_id = document.id
);

SELECT count(*) AS documents_without_event
FROM fiscal_documents AS document
WHERE NOT EXISTS (
    SELECT 1
    FROM outbox_messages AS event
    WHERE event.document_id = document.id
);

SELECT count(*) AS documents_without_inbox_record
FROM fiscal_documents AS document
WHERE NOT EXISTS (
    SELECT 1
    FROM fiscal_document_inbox AS inbox
    WHERE inbox.document_id = document.id
);

SELECT count(*) AS documents_without_summary
FROM fiscal_documents AS document
WHERE NOT EXISTS (
    SELECT 1
    FROM fiscal_document_summaries AS summary
    WHERE summary.document_id = document.id
);

SELECT
    count(*) - count(DISTINCT (document_type, fiscal_identity)) AS duplicate_document_identities,
    count(*) - count(DISTINCT content_hash) AS duplicate_content_hashes
FROM fiscal_documents;

SELECT document_type, count(*) AS documents
FROM fiscal_documents
GROUP BY document_type
ORDER BY document_type;

SELECT state_code, count(*) AS documents
FROM fiscal_documents
GROUP BY state_code
ORDER BY state_code NULLS FIRST;

SELECT outcome, count(*) AS inbox_records
FROM fiscal_document_inbox
GROUP BY outcome
ORDER BY outcome;
