ALTER TABLE project_work_items
    DROP CONSTRAINT ck_project_work_items_definition_state,
    ADD CONSTRAINT ck_project_work_items_definition_state
        CHECK (definition_state IN ('Discussing', 'Draft', 'ReadyForDevelopment', 'InDevelopment', 'Frozen', 'Superseded'));
