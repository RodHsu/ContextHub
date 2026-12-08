ALTER TABLE canonical_tag_telemetry_events
    ADD COLUMN result_count integer NULL,
    ADD COLUMN locale varchar(64) NULL,
    ADD CONSTRAINT ck_canonical_tag_telemetry_result_count
        CHECK (result_count >= 0) NOT VALID;
