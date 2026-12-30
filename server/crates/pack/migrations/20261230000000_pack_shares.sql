ALTER TABLE packs
    ADD COLUMN share_code text UNIQUE,
    ADD COLUMN share_manifest jsonb,
    ADD CONSTRAINT complete_share CHECK ((share_code IS NULL) = (share_manifest IS NULL));
