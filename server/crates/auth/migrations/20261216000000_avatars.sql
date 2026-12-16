-- Telegram avatars are refreshed daily and stored in S3 as avatars/<account id>.jpg.
-- avatar_file_unique_id identifies the Telegram photo size that produced the stored JPEG.
ALTER TABLE accounts
    ADD COLUMN avatar_checked_at TIMESTAMPTZ,
    ADD COLUMN avatar_updated_at TIMESTAMPTZ,
    ADD COLUMN avatar_file_unique_id TEXT;

CREATE INDEX accounts_avatar_checked_idx ON accounts (avatar_checked_at NULLS FIRST);
