use async_trait::async_trait;
use reqwest::Client;
use serde::{de::DeserializeOwned, Deserialize, Serialize};
use serde_json::{json, Value};
use std::time::Duration;

use crate::avatar::{AvatarSource, TelegramPhotoSize};

const MAX_TELEGRAM_RETRY_AFTER: Duration = Duration::from_secs(300);

#[derive(Clone, Debug, Deserialize)]
pub struct TelegramUser {
    pub id: i64,
    pub username: Option<String>,
}

#[derive(Clone, Debug, Deserialize)]
pub struct TelegramChat {
    pub id: i64,
    #[serde(rename = "type")]
    pub kind: String,
}

#[derive(Clone, Debug, Deserialize)]
pub struct TelegramMessage {
    pub message_id: i64,
    pub from: Option<TelegramUser>,
    pub chat: TelegramChat,
    pub text: Option<String>,
}

#[derive(Clone, Debug, Deserialize)]
pub struct TelegramCallbackQuery {
    pub id: String,
    pub from: TelegramUser,
    pub message: Option<TelegramMessage>,
    pub data: Option<String>,
}

#[derive(Clone, Debug, Deserialize)]
pub struct TelegramUpdate {
    pub update_id: i64,
    pub message: Option<TelegramMessage>,
    pub callback_query: Option<TelegramCallbackQuery>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct InlineButton {
    pub text: String,
    pub callback_data: String,
}

#[derive(Clone, Copy, Debug)]
pub struct SentMessage {
    pub chat_id: i64,
    pub message_id: i64,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum BotError {
    Transient,
    Permanent,
}

impl BotError {
    pub fn is_permanent(self) -> bool {
        self == Self::Permanent
    }
}

#[async_trait]
pub trait BotClient: Send + Sync {
    async fn get_me(&self) -> Result<TelegramUser, BotError>;
    async fn get_updates(
        &self,
        offset: i64,
        timeout_seconds: u64,
    ) -> Result<Vec<TelegramUpdate>, BotError>;
    async fn send_message(
        &self,
        chat_id: i64,
        text: &str,
        keyboard: &[Vec<InlineButton>],
    ) -> Result<SentMessage, BotError>;
    async fn edit_message_text(
        &self,
        chat_id: i64,
        message_id: i64,
        text: &str,
    ) -> Result<(), BotError>;
    async fn answer_callback_query(
        &self,
        callback_query_id: &str,
        text: Option<&str>,
    ) -> Result<(), BotError>;
}

pub struct ReqwestBotClient {
    token: String,
    client: Client,
}

impl ReqwestBotClient {
    pub fn new(token: String) -> Result<Self, BotError> {
        let client = Client::builder()
            .timeout(std::time::Duration::from_secs(45))
            .build()
            .map_err(|_| BotError::Transient)?;
        Ok(Self { token, client })
    }

    async fn call<T: DeserializeOwned>(&self, method: &str, payload: Value) -> Result<T, BotError> {
        let url = format!("https://api.telegram.org/bot{}/{method}", self.token);
        let response = self
            .client
            .post(url)
            .json(&payload)
            .send()
            .await
            .map_err(|_| BotError::Transient)?;
        if !response.status().is_success() {
            let status = response.status();
            if status == reqwest::StatusCode::TOO_MANY_REQUESTS {
                let parameters = response
                    .json::<TelegramErrorResponse>()
                    .await
                    .ok()
                    .and_then(|error| error.parameters);
                wait_for_retry_after(parameters.and_then(|parameters| parameters.retry_after))
                    .await;
                return Err(BotError::Transient);
            }
            return Err(classify_http_status(status));
        }
        let result: TelegramResponse<T> = response.json().await.map_err(|_| BotError::Transient)?;
        if !result.ok {
            if result.error_code == Some(429) {
                wait_for_retry_after(
                    result
                        .parameters
                        .and_then(|parameters| parameters.retry_after),
                )
                .await;
                return Err(BotError::Transient);
            }
            return Err(classify_api_error_code(result.error_code));
        }
        result.result.ok_or(BotError::Transient)
    }
}

fn classify_http_status(status: reqwest::StatusCode) -> BotError {
    if status.is_client_error() && status != reqwest::StatusCode::TOO_MANY_REQUESTS {
        BotError::Permanent
    } else {
        BotError::Transient
    }
}

fn classify_api_error_code(error_code: Option<u16>) -> BotError {
    if error_code.is_some_and(|code| (400..500).contains(&code) && code != 429) {
        BotError::Permanent
    } else {
        BotError::Transient
    }
}

fn retry_after_delay(retry_after: Option<u64>) -> Option<Duration> {
    retry_after
        .filter(|seconds| *seconds > 0)
        .map(|seconds| Duration::from_secs(seconds).min(MAX_TELEGRAM_RETRY_AFTER))
}

async fn wait_for_retry_after(retry_after: Option<u64>) {
    if let Some(delay) = retry_after_delay(retry_after) {
        tokio::time::sleep(delay).await;
    }
}

#[async_trait]
impl BotClient for ReqwestBotClient {
    async fn get_me(&self) -> Result<TelegramUser, BotError> {
        self.call("getMe", json!({})).await
    }

    async fn get_updates(
        &self,
        offset: i64,
        timeout_seconds: u64,
    ) -> Result<Vec<TelegramUpdate>, BotError> {
        self.call(
            "getUpdates",
            json!({
                "offset": offset,
                "timeout": timeout_seconds,
                "allowed_updates": ["message", "callback_query"]
            }),
        )
        .await
    }

    async fn send_message(
        &self,
        chat_id: i64,
        text: &str,
        keyboard: &[Vec<InlineButton>],
    ) -> Result<SentMessage, BotError> {
        let mut payload = json!({"chat_id": chat_id, "text": text});
        if !keyboard.is_empty() {
            payload["reply_markup"] = json!({"inline_keyboard": keyboard});
        }
        let message: TelegramMessage = self.call("sendMessage", payload).await?;
        Ok(SentMessage {
            chat_id: message.chat.id,
            message_id: message.message_id,
        })
    }

    async fn edit_message_text(
        &self,
        chat_id: i64,
        message_id: i64,
        text: &str,
    ) -> Result<(), BotError> {
        let _: Value = self
            .call(
                "editMessageText",
                json!({"chat_id": chat_id, "message_id": message_id, "text": text}),
            )
            .await?;
        Ok(())
    }

    async fn answer_callback_query(
        &self,
        callback_query_id: &str,
        text: Option<&str>,
    ) -> Result<(), BotError> {
        let _: bool = self
            .call(
                "answerCallbackQuery",
                json!({"callback_query_id": callback_query_id, "text": text}),
            )
            .await?;
        Ok(())
    }
}

#[async_trait]
impl AvatarSource for ReqwestBotClient {
    async fn current_profile_photo(
        &self,
        telegram_id: i64,
    ) -> Result<Vec<TelegramPhotoSize>, BotError> {
        let photos: TelegramProfilePhotos = self
            .call(
                "getUserProfilePhotos",
                json!({"user_id": telegram_id, "limit": 1}),
            )
            .await?;
        Ok(photos.photos.into_iter().next().unwrap_or_default())
    }

    async fn download(&self, file_id: &str, max_bytes: usize) -> Result<Vec<u8>, BotError> {
        let file: TelegramFile = self.call("getFile", json!({"file_id": file_id})).await?;
        if file.file_size.is_some_and(|size| size > max_bytes as u64) {
            return Err(BotError::Permanent);
        }
        let path = file.file_path.ok_or(BotError::Permanent)?;
        // The URL contains the bot token, so request errors are mapped without being logged.
        let url = format!("https://api.telegram.org/file/bot{}/{path}", self.token);
        let mut response = self
            .client
            .get(url)
            .send()
            .await
            .map_err(|_| BotError::Transient)?;
        if !response.status().is_success() {
            return Err(classify_http_status(response.status()));
        }
        let mut bytes = Vec::new();
        while let Some(chunk) = response.chunk().await.map_err(|_| BotError::Transient)? {
            if bytes.len() + chunk.len() > max_bytes {
                return Err(BotError::Permanent);
            }
            bytes.extend_from_slice(&chunk);
        }
        Ok(bytes)
    }
}

#[derive(Deserialize)]
struct TelegramProfilePhotos {
    photos: Vec<Vec<TelegramPhotoSize>>,
}

#[derive(Deserialize)]
struct TelegramFile {
    file_path: Option<String>,
    file_size: Option<u64>,
}

#[derive(Deserialize)]
struct TelegramResponse<T> {
    ok: bool,
    result: Option<T>,
    error_code: Option<u16>,
    parameters: Option<TelegramParameters>,
}

#[derive(Deserialize)]
struct TelegramErrorResponse {
    parameters: Option<TelegramParameters>,
}

#[derive(Deserialize)]
struct TelegramParameters {
    retry_after: Option<u64>,
}

#[cfg(test)]
mod tests {
    use reqwest::StatusCode;

    use std::time::Duration;

    use super::{
        classify_api_error_code, classify_http_status, retry_after_delay, BotError,
        MAX_TELEGRAM_RETRY_AFTER,
    };

    #[test]
    fn telegram_client_errors_are_permanent_and_server_errors_retry() {
        assert_eq!(
            classify_http_status(StatusCode::BAD_REQUEST),
            BotError::Permanent
        );
        assert_eq!(
            classify_http_status(StatusCode::INTERNAL_SERVER_ERROR),
            BotError::Transient
        );
        assert_eq!(
            classify_http_status(StatusCode::TOO_MANY_REQUESTS),
            BotError::Transient
        );
        assert_eq!(classify_api_error_code(Some(400)), BotError::Permanent);
        assert_eq!(classify_api_error_code(Some(429)), BotError::Transient);
        assert_eq!(classify_api_error_code(Some(500)), BotError::Transient);
        assert_eq!(classify_api_error_code(None), BotError::Transient);
    }

    #[test]
    fn telegram_retry_after_is_respected_and_capped() {
        assert_eq!(retry_after_delay(Some(7)), Some(Duration::from_secs(7)));
        assert_eq!(retry_after_delay(Some(0)), None);
        assert_eq!(
            retry_after_delay(Some(u64::MAX)),
            Some(MAX_TELEGRAM_RETRY_AFTER)
        );
    }
}
