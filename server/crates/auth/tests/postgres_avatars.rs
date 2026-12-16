use std::{
    collections::HashMap,
    env,
    io::Cursor,
    sync::{Arc, Mutex, RwLock},
};

use async_trait::async_trait;
use axum::{
    body::{to_bytes, Body},
    http::{Request, StatusCode},
};
use hako_auth::{
    api::{public_router, AppState},
    avatar::{
        avatar_key, refresh_account, AvatarSource, AvatarStore, RefreshOutcome, StoreError,
        TelegramPhotoSize, AVATAR_SIZE,
    },
    clock::{Clock, SharedClock},
    crypto::hash,
    rate_limit::RateLimiter,
    service::{AuthService, MeResponse},
    telegram::BotError,
};
use image::{codecs::jpeg::JpegEncoder, ImageBuffer, Rgb};
use sqlx::postgres::PgPoolOptions;
use time::{Duration, OffsetDateTime};
use tower::ServiceExt;
use uuid::Uuid;

struct FixedClock(RwLock<OffsetDateTime>);

impl Clock for FixedClock {
    fn now(&self) -> OffsetDateTime {
        *self.0.read().expect("clock")
    }
}

#[derive(Default)]
struct FakeTelegram {
    photo: Mutex<Option<Vec<TelegramPhotoSize>>>,
    transient: Mutex<bool>,
    permanent: Mutex<bool>,
    downloads: Mutex<u32>,
}

#[async_trait]
impl AvatarSource for FakeTelegram {
    async fn current_profile_photo(
        &self,
        _telegram_id: i64,
    ) -> Result<Vec<TelegramPhotoSize>, BotError> {
        if *self.transient.lock().expect("transient") {
            return Err(BotError::Transient);
        }
        if *self.permanent.lock().expect("permanent") {
            return Err(BotError::Permanent);
        }
        Ok(self
            .photo
            .lock()
            .expect("photo")
            .clone()
            .unwrap_or_default())
    }

    async fn download(&self, _file_id: &str, _max_bytes: usize) -> Result<Vec<u8>, BotError> {
        *self.downloads.lock().expect("downloads") += 1;
        let source = ImageBuffer::from_pixel(320, 320, Rgb([20u8, 120, 220]));
        let mut jpeg = Vec::new();
        JpegEncoder::new(&mut jpeg)
            .encode_image(&source)
            .expect("encode photo");
        Ok(jpeg)
    }
}

#[derive(Default)]
struct MemoryStore(Mutex<HashMap<String, Vec<u8>>>);

#[async_trait]
impl AvatarStore for MemoryStore {
    async fn put(&self, key: &str, jpeg: Vec<u8>) -> Result<(), StoreError> {
        self.0.lock().expect("store").insert(key.to_owned(), jpeg);
        Ok(())
    }

    async fn get(&self, key: &str) -> Result<Option<Vec<u8>>, StoreError> {
        Ok(self.0.lock().expect("store").get(key).cloned())
    }

    async fn delete(&self, key: &str) -> Result<(), StoreError> {
        self.0.lock().expect("store").remove(key);
        Ok(())
    }
}

fn photo(unique: &str) -> Vec<TelegramPhotoSize> {
    vec![TelegramPhotoSize {
        file_id: format!("file-{unique}"),
        file_unique_id: unique.to_owned(),
        width: 160,
        height: 160,
    }]
}

#[tokio::test]
async fn postgres_avatar_refresh_and_download() {
    let Ok(database_url) = env::var("HAKO_TEST_DATABASE_URL") else {
        println!("SKIP: HAKO_TEST_DATABASE_URL is unset; avatar integration coverage was not run.");
        return;
    };
    let pool = PgPoolOptions::new()
        .max_connections(5)
        .connect(&database_url)
        .await
        .expect("connect HAKO_TEST_DATABASE_URL");
    sqlx::migrate!("./migrations")
        .run(&pool)
        .await
        .expect("apply auth migrations");

    let now = OffsetDateTime::from_unix_timestamp(OffsetDateTime::now_utc().unix_timestamp())
        .expect("whole-second clock");
    let clock = Arc::new(FixedClock(RwLock::new(now)));
    let shared: SharedClock = clock.clone();
    let auth = AuthService::new(pool.clone(), shared);
    let account_id = Uuid::new_v4();
    let telegram_id = 7_000_000_000_000_000
        + now.unix_timestamp() * 1_000
        + i64::from(std::process::id() % 1_000);
    sqlx::query(
        "INSERT INTO accounts (id, telegram_id, username, chat_id, created_at, updated_at) \
         VALUES ($1, $2, $3, $2, $4, $4)",
    )
    .bind(account_id)
    .bind(telegram_id)
    .bind(format!("avatar_{}", account_id.simple()))
    .bind(now)
    .execute(&pool)
    .await
    .expect("insert account");
    let token = format!("avatar-token-{account_id}");
    sqlx::query(
        "INSERT INTO sessions (id, account_id, token_hash, device_name, created_at, last_used_at, expires_at) \
         VALUES ($1, $2, $3, 'Test PC', $4, $4, $5)",
    )
    .bind(Uuid::new_v4())
    .bind(account_id)
    .bind(hash(token.as_bytes()))
    .bind(now)
    .bind(now + Duration::days(14))
    .execute(&pool)
    .await
    .expect("insert session");

    let telegram = FakeTelegram::default();
    let store = Arc::new(MemoryStore::default());
    let due = |auth: AuthService| async move {
        auth.due_avatars(1_000)
            .await
            .expect("due avatars")
            .into_iter()
            .find(|due| due.account_id == account_id)
    };

    // A new account is due at once; a transient Telegram failure leaves it due.
    *telegram.transient.lock().expect("transient") = true;
    let account = due(auth.clone()).await.expect("new account is due");
    assert_eq!(
        refresh_account(&auth, &telegram, store.as_ref(), &account).await,
        RefreshOutcome::Retry
    );
    assert!(due(auth.clone()).await.is_some());

    // The photo is stored as a 128×128 JPEG and exposed through /me and /v1/auth/avatar.
    *telegram.transient.lock().expect("transient") = false;
    *telegram.photo.lock().expect("photo") = Some(photo("first"));
    assert_eq!(
        refresh_account(&auth, &telegram, store.as_ref(), &account).await,
        RefreshOutcome::Updated
    );
    assert!(due(auth.clone()).await.is_none());
    let jpeg = store
        .get(&avatar_key(account_id))
        .await
        .expect("store")
        .expect("stored");
    let decoded = image::ImageReader::new(Cursor::new(&jpeg))
        .with_guessed_format()
        .expect("format")
        .decode()
        .expect("decode avatar");
    assert_eq!(
        (decoded.width(), decoded.height()),
        (AVATAR_SIZE, AVATAR_SIZE)
    );

    let state = AppState {
        auth: auth.clone(),
        bot_username: Arc::new(tokio::sync::RwLock::new(Some("hako_test_bot".to_owned()))),
        service_secret: Arc::from("test-service-secret-value"),
        trusted_proxies: Arc::new(Vec::new()),
        rate_limiter: Arc::new(std::sync::Mutex::new(RateLimiter::default())),
        avatars: Some(store.clone()),
    };
    let app = public_router(state);
    let get = |uri: &'static str, token: String| {
        let app = app.clone();
        async move {
            let response = app
                .oneshot(
                    Request::builder()
                        .uri(uri)
                        .header("Authorization", format!("Bearer {token}"))
                        .body(Body::empty())
                        .expect("request"),
                )
                .await
                .expect("response");
            let status = response.status();
            let content_type = response
                .headers()
                .get("content-type")
                .map(|value| value.to_str().expect("header").to_owned());
            let body = to_bytes(response.into_body(), usize::MAX)
                .await
                .expect("body");
            (status, content_type, body.to_vec())
        }
    };
    let (status, _, body) = get("/v1/auth/me", token.clone()).await;
    assert_eq!(status, StatusCode::OK);
    let me: MeResponse = serde_json::from_slice(&body).expect("me json");
    assert!(me.avatar_updated_at.is_some());
    let (status, content_type, body) = get("/v1/auth/avatar", token.clone()).await;
    assert_eq!(status, StatusCode::OK);
    assert_eq!(content_type.as_deref(), Some("image/jpeg"));
    assert_eq!(body, jpeg);
    let (status, _, _) = get("/v1/auth/avatar", "wrong-token".to_owned()).await;
    assert_eq!(status, StatusCode::UNAUTHORIZED);

    // A day later the same Telegram photo is not downloaded again.
    *clock.0.write().expect("clock") = now + Duration::days(1);
    let account = due(auth.clone()).await.expect("due after a day");
    assert_eq!(
        refresh_account(&auth, &telegram, store.as_ref(), &account).await,
        RefreshOutcome::Unchanged
    );
    assert_eq!(*telegram.downloads.lock().expect("downloads"), 1);

    // A permanent Telegram error (for example a revoked bot token) keeps the stored avatar.
    // A deferred account comes back an hour later instead of staying at the head of the queue.
    *clock.0.write().expect("clock") = now + Duration::days(1) + Duration::hours(1);
    *telegram.permanent.lock().expect("permanent") = true;
    auth.defer_avatar(account_id).await.expect("defer");
    assert!(due(auth.clone()).await.is_none());
    *clock.0.write().expect("clock") = now + Duration::days(1) + Duration::hours(2);
    let account = due(auth.clone())
        .await
        .expect("due an hour after a deferral");
    assert_eq!(
        refresh_account(&auth, &telegram, store.as_ref(), &account).await,
        RefreshOutcome::Unchanged
    );
    assert!(store
        .get(&avatar_key(account_id))
        .await
        .expect("store")
        .is_some());
    *telegram.permanent.lock().expect("permanent") = false;

    // Removing the Telegram photo removes the stored avatar.
    *clock.0.write().expect("clock") = now + Duration::days(3);
    *telegram.photo.lock().expect("photo") = None;
    let account = due(auth.clone()).await.expect("due after three days");
    assert_eq!(
        refresh_account(&auth, &telegram, store.as_ref(), &account).await,
        RefreshOutcome::Removed
    );
    assert!(store
        .get(&avatar_key(account_id))
        .await
        .expect("store")
        .is_none());
    let (status, _, body) = get("/v1/auth/me", token.clone()).await;
    assert_eq!(status, StatusCode::OK);
    let me: MeResponse = serde_json::from_slice(&body).expect("me json");
    assert!(me.avatar_updated_at.is_none());
    let (status, _, _) = get("/v1/auth/avatar", token).await;
    assert_eq!(status, StatusCode::NOT_FOUND);

    pool.close().await;
}
