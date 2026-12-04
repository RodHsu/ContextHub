-- Historical receipts and retained writers have no recorded pre-adjudication version.
ALTER TABLE conversation_adjudications ADD COLUMN source_updated_at timestamptz NULL;
