//! Telegram profile avatars: a daily worker copies each account's current photo to S3 as a 128×128 JPEG.

use std::{io::Cursor, sync::Arc, time::Duration};

use async_trait::async_trait;
use aws_credential_types::Credentials;
use aws_sdk_s3::{primitives::ByteStream, Client};
use image::{codecs::jpeg::JpegEncoder, imageops::FilterType, ImageReader, Limits};
use serde::Deserialize;
use uuid::Uuid;

use crate::{service::AuthService, telegram::BotError};

pub const AVATAR_SIZE: u32 = 128;
/// Telegram profile photo sizes are at most 640 px; anything this large is not a profile photo.
pub const MAX_SOURCE_BYTES: usize = 5 * 1024 * 1024;
const MAX_SOURCE_DIMENSION: u32 = 4096;
const JPEG_QUALITY: u8 = 85;
const BATCH_SIZE: i64 = 20;
const IDLE_DELAY: Duration = Duration::from_secs(600);
const ACCOUNT_DELAY: Duration = Duration::from_secs(1);

#[derive(Clone, Debug)]
pub struct AvatarStoreConfig {
    pub endpoint: String,
    pub region: String,
    pub bucket: String,
    pub access_key_id: String,
    pub secret_access_key: String,
    pub path_style: bool,
}

#[derive(Debug, Clone, Copy)]
pub struct StoreError;

#[async_trait]
pub trait AvatarStore: Send + Sync {
    async fn put(&self, key: &str, jpeg: Vec<u8>) -> Result<(), StoreError>;
    /// The stored object, or `None` when the bucket has no such key.
    async fn get(&self, key: &str) -> Result<Option<Vec<u8>>, StoreError>;
    async fn delete(&self, key: &str) -> Result<(), StoreError>;
}

pub fn avatar_key(account_id: Uuid) -> String {
    format!("avatars/{account_id}.jpg")
}

pub struct S3AvatarStore {
    client: Client,
    bucket: String,
}

impl S3AvatarStore {
    pub async fn new(config: &AvatarStoreConfig) -> Self {
        let credentials = Credentials::new(
            config.access_key_id.clone(),
            config.secret_access_key.clone(),
            None,
            None,
            "hako-auth",
        );
        let shared = aws_config::defaults(aws_config::BehaviorVersion::latest())
            .region(aws_config::Region::new(config.region.clone()))
            .credentials_provider(credentials)
            .load()
            .await;
        let s3_config = aws_sdk_s3::config::Builder::from(&shared)
            .timeout_config(
                aws_config::timeout::TimeoutConfig::builder()
                    .operation_timeout(Duration::from_secs(30))
                    .build(),
            )
            .endpoint_url(&config.endpoint)
            .force_path_style(config.path_style)
            .build();
        Self {
            client: Client::from_conf(s3_config),
            bucket: config.bucket.clone(),
        }
    }
}

#[async_trait]
impl AvatarStore for S3AvatarStore {
    async fn put(&self, key: &str, jpeg: Vec<u8>) -> Result<(), StoreError> {
        self.client
            .put_object()
            .bucket(&self.bucket)
            .key(key)
            .content_length(jpeg.len() as i64)
            .content_type("image/jpeg")
            .body(ByteStream::from(jpeg))
            .send()
            .await
            .map_err(|_| StoreError)?;
        Ok(())
    }

    async fn get(&self, key: &str) -> Result<Option<Vec<u8>>, StoreError> {
        let output = match self
            .client
            .get_object()
            .bucket(&self.bucket)
            .key(key)
            .send()
            .await
        {
            Ok(output) => output,
            Err(error)
                if error
                    .as_service_error()
                    .is_some_and(|error| error.is_no_such_key()) =>
            {
                return Ok(None)
            }
            Err(_) => return Err(StoreError),
        };
        let bytes = output.body.collect().await.map_err(|_| StoreError)?;
        Ok(Some(bytes.into_bytes().to_vec()))
    }

    async fn delete(&self, key: &str) -> Result<(), StoreError> {
        self.client
            .delete_object()
            .bucket(&self.bucket)
            .key(key)
            .send()
            .await
            .map_err(|_| StoreError)?;
        Ok(())
    }
}

#[derive(Clone, Debug, Deserialize, PartialEq, Eq)]
pub struct TelegramPhotoSize {
    pub file_id: String,
    pub file_unique_id: String,
    pub width: u32,
    pub height: u32,
}

/// Telegram calls needed for avatars, separate from `BotClient` so bot tests need not fake them.
#[async_trait]
pub trait AvatarSource: Send + Sync {
    /// Sizes of the user's current profile photo, or an empty list when it is absent or hidden.
    async fn current_profile_photo(
        &self,
        telegram_id: i64,
    ) -> Result<Vec<TelegramPhotoSize>, BotError>;
    async fn download(&self, file_id: &str, max_bytes: usize) -> Result<Vec<u8>, BotError>;
}

/// The smallest photo size that still covers the avatar, or the largest one when all are smaller.
pub fn pick_photo_size(sizes: &[TelegramPhotoSize]) -> Option<&TelegramPhotoSize> {
    sizes
        .iter()
        .filter(|size| size.width.min(size.height) >= AVATAR_SIZE)
        .min_by_key(|size| size.width * size.height)
        .or_else(|| sizes.iter().max_by_key(|size| size.width * size.height))
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct InvalidImage;

/// Center-crops the image to a square and encodes it as a 128×128 JPEG.
pub fn render_avatar(source: &[u8]) -> Result<Vec<u8>, InvalidImage> {
    let mut reader = ImageReader::new(Cursor::new(source))
        .with_guessed_format()
        .map_err(|_| InvalidImage)?;
    let mut limits = Limits::default();
    limits.max_image_width = Some(MAX_SOURCE_DIMENSION);
    limits.max_image_height = Some(MAX_SOURCE_DIMENSION);
    limits.max_alloc = Some(64 * 1024 * 1024);
    reader.limits(limits);
    let image = reader.decode().map_err(|_| InvalidImage)?;
    // Cropping first keeps the resize small even for very wide or tall images.
    let side = image.width().min(image.height());
    let square = image
        .crop_imm(
            (image.width() - side) / 2,
            (image.height() - side) / 2,
            side,
            side,
        )
        .resize_exact(AVATAR_SIZE, AVATAR_SIZE, FilterType::Lanczos3)
        .to_rgb8();
    let mut jpeg = Vec::new();
    JpegEncoder::new_with_quality(&mut jpeg, JPEG_QUALITY)
        .encode_image(&square)
        .map_err(|_| InvalidImage)?;
    Ok(jpeg)
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum RefreshOutcome {
    Updated,
    Unchanged,
    Removed,
    /// Telegram or S3 is temporarily unavailable; the account stays due and is retried later.
    Retry,
}

/// Brings one account's stored avatar in line with its current Telegram profile photo.
pub async fn refresh_account(
    auth: &AuthService,
    source: &dyn AvatarSource,
    store: &dyn AvatarStore,
    account: &DueAvatar,
) -> RefreshOutcome {
    let key = avatar_key(account.account_id);
    let sizes = match source.current_profile_photo(account.telegram_id).await {
        Ok(sizes) => sizes,
        Err(BotError::Transient) => return RefreshOutcome::Retry,
        // A permanent error may come from a bad bot token rather than the user, so the stored
        // avatar is kept and the account is checked again tomorrow.
        Err(BotError::Permanent) => {
            return match auth.mark_avatar_checked(account.account_id).await {
                Ok(()) => RefreshOutcome::Unchanged,
                Err(_) => RefreshOutcome::Retry,
            }
        }
    };

    let Some(size) = pick_photo_size(&sizes) else {
        // The database forgets the avatar first, so clients never ask for a deleted object.
        if auth.set_avatar(account.account_id, None).await.is_err() {
            return RefreshOutcome::Retry;
        }
        if account.file_unique_id.is_some() && store.delete(&key).await.is_err() {
            tracing::warn!("failed to delete a removed avatar object");
        }
        return RefreshOutcome::Removed;
    };

    if account.file_unique_id.as_deref() == Some(size.file_unique_id.as_str()) {
        return match auth.mark_avatar_checked(account.account_id).await {
            Ok(()) => RefreshOutcome::Unchanged,
            Err(_) => RefreshOutcome::Retry,
        };
    }

    let jpeg = match source.download(&size.file_id, MAX_SOURCE_BYTES).await {
        Ok(bytes) => render_avatar(&bytes).ok(),
        Err(BotError::Transient) => return RefreshOutcome::Retry,
        Err(BotError::Permanent) => None,
    };
    let Some(jpeg) = jpeg else {
        // An unreadable photo is skipped until tomorrow instead of being retried in a loop.
        return match auth.mark_avatar_checked(account.account_id).await {
            Ok(()) => RefreshOutcome::Unchanged,
            Err(_) => RefreshOutcome::Retry,
        };
    };
    if store.put(&key, jpeg).await.is_err() {
        return RefreshOutcome::Retry;
    }
    match auth
        .set_avatar(account.account_id, Some(&size.file_unique_id))
        .await
    {
        Ok(()) => RefreshOutcome::Updated,
        Err(_) => RefreshOutcome::Retry,
    }
}

#[derive(Clone, Debug)]
pub struct DueAvatar {
    pub account_id: Uuid,
    pub telegram_id: i64,
    pub file_unique_id: Option<String>,
}

pub async fn run_avatar_worker(
    auth: AuthService,
    source: Arc<dyn AvatarSource>,
    store: Arc<dyn AvatarStore>,
) {
    loop {
        let due = match auth.due_avatars(BATCH_SIZE).await {
            Ok(due) => due,
            Err(_) => {
                tracing::warn!("failed to read accounts due for an avatar refresh");
                tokio::time::sleep(IDLE_DELAY).await;
                continue;
            }
        };
        let mut retries = 0;
        for account in &due {
            if refresh_account(&auth, source.as_ref(), store.as_ref(), account).await
                == RefreshOutcome::Retry
            {
                retries += 1;
                // A failing account moves back in the queue so it cannot block the others.
                if auth.defer_avatar(account.account_id).await.is_err() {
                    tracing::warn!("failed to postpone an avatar refresh");
                }
            }
            tokio::time::sleep(ACCOUNT_DELAY).await;
        }
        if retries > 0 {
            tracing::warn!(retries, "some avatar refreshes failed; retrying later");
        }
        // A full batch with some successes means more accounts may be due right away.
        if due.len() < BATCH_SIZE as usize || retries == due.len() {
            tokio::time::sleep(IDLE_DELAY).await;
        }
    }
}

#[cfg(test)]
mod tests {
    use image::{ImageBuffer, Rgb};

    use super::*;

    fn size(id: &str, width: u32, height: u32) -> TelegramPhotoSize {
        TelegramPhotoSize {
            file_id: id.to_owned(),
            file_unique_id: format!("u-{id}"),
            width,
            height,
        }
    }

    #[test]
    fn picks_smallest_size_covering_the_avatar() {
        let sizes = [size("a", 160, 160), size("b", 640, 640), size("c", 96, 96)];
        assert_eq!(
            pick_photo_size(&sizes).map(|s| s.file_id.as_str()),
            Some("a")
        );
        let small = [size("c", 96, 96), size("d", 120, 120)];
        assert_eq!(
            pick_photo_size(&small).map(|s| s.file_id.as_str()),
            Some("d")
        );
        assert_eq!(pick_photo_size(&[]), None);
    }

    #[test]
    fn renders_a_square_jpeg() {
        let source = ImageBuffer::from_pixel(320, 200, Rgb([200u8, 40, 40]));
        let mut encoded = Vec::new();
        JpegEncoder::new(&mut encoded)
            .encode_image(&source)
            .expect("encode source");

        let avatar = render_avatar(&encoded).expect("render avatar");
        let decoded = image::load_from_memory(&avatar).expect("decode avatar");
        assert_eq!(
            (decoded.width(), decoded.height()),
            (AVATAR_SIZE, AVATAR_SIZE)
        );
        assert_eq!(&avatar[..2], &[0xFF, 0xD8]);
    }

    #[test]
    fn rejects_non_images() {
        assert_eq!(render_avatar(b"not an image"), Err(InvalidImage));
    }
}
