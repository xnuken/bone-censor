//! The relay itself. It is a set of mailboxes:
//!
//!   PUT /v1/box/<id>              store the latest message
//!   GET /v1/box/<id>?since=<ts>   200 with it if newer than ts, 204 if not,
//!                                 404 if there's none
//!
//! A mailbox id is a hash of the pairing secret, and its message is encrypted
//! with a key derived from that secret, so the relay can't read it or tell
//! who it belongs to. Writes are signed with a key also derived from the
//! secret; the first write to a mailbox fixes that key, and later writes
//! must use it, so nobody without the secret can replace a message. Each
//! write must be newer than the one it replaces. Messages expire after
//! TTL_SECONDS.
//!
//! A PUT body is JSON: { key, ts, data, sig }, with key (Ed25519 public key,
//! 32 bytes), data and sig (64 bytes) in base64, and ts the message's issue
//! time in Unix milliseconds. sig covers
//!   UTF-8 "bcrelay1\n<id>\n<ts>\n" followed by the bytes of data.
//!
//! Mailboxes are files in the data directory, `<id>.json`, holding
//! { key, ts, data, expires } with expires in Unix milliseconds.

use std::io::ErrorKind;
use std::path::PathBuf;

use axum::body::{Body, to_bytes};
use axum::http::{HeaderValue, Method, Request, StatusCode, header};
use axum::response::Response;
use base64::Engine;
use base64::engine::general_purpose::STANDARD as BASE64;
use ed25519_dalek::{Signature, VerifyingKey};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use tokio::sync::Mutex;

pub const TTL_SECONDS: i64 = 7 * 24 * 3600;
pub const MAX_BODY: usize = 400 * 1024;

const MAX_DATA: usize = 256 * 1024;
const MAX_FUTURE_MS: i64 = 24 * 3600 * 1000;
const MAX_SAFE_INTEGER: i64 = (1 << 53) - 1;

#[derive(Serialize, Deserialize)]
struct Mailbox {
    key: String,
    ts: i64,
    data: String,
    expires: i64,
}

/// Mailboxes as files in a directory. Writes to one mailbox run one at a
/// time: a PUT reads the mailbox, checks the new message against it, then
/// writes, so two overlapping writes could otherwise both pass the check
/// and let the older one land last.
pub struct Store {
    dir: PathBuf,
    /// Striped by the id's first byte, so there's nothing to clean up.
    locks: Vec<Mutex<()>>,
}

impl Store {
    pub async fn open(dir: impl Into<PathBuf>) -> std::io::Result<Store> {
        let dir = dir.into();
        tokio::fs::create_dir_all(&dir).await?;
        Ok(Store { dir, locks: (0..256).map(|_| Mutex::new(())).collect() })
    }

    fn lock(&self, id: &str) -> &Mutex<()> {
        &self.locks[u8::from_str_radix(&id[..2], 16).unwrap_or(0) as usize]
    }

    fn path(&self, id: &str) -> PathBuf {
        self.dir.join(format!("{id}.json"))
    }

    async fn get(&self, id: &str, now: i64) -> std::io::Result<Option<Mailbox>> {
        match tokio::fs::read(self.path(id)).await {
            Ok(bytes) => Ok(serde_json::from_slice::<Mailbox>(&bytes).ok().filter(|b| b.expires > now)),
            Err(e) if e.kind() == ErrorKind::NotFound => Ok(None),
            Err(e) => Err(e),
        }
    }

    /// Call with the mailbox's lock held.
    async fn put(&self, id: &str, mailbox: &Mailbox) -> std::io::Result<()> {
        let file = self.path(id);
        let tmp = self.dir.join(format!("{id}.json.tmp"));
        tokio::fs::write(&tmp, serde_json::to_vec(mailbox)?).await?;
        tokio::fs::rename(&tmp, &file).await
    }

    /// Deletes expired mailboxes, and anything a crash left half-written.
    pub async fn sweep(&self, now: i64) -> std::io::Result<()> {
        let mut entries = tokio::fs::read_dir(&self.dir).await?;
        while let Some(entry) = entries.next_entry().await? {
            let name = entry.file_name();
            let Some(name) = name.to_str() else { continue };
            let Some(id) = name.get(..64).filter(|id| is_id(id)) else { continue };
            let _guard = self.lock(id).lock().await;
            let stale = if name == format!("{id}.json") {
                match tokio::fs::read(entry.path()).await {
                    Ok(bytes) => serde_json::from_slice::<Mailbox>(&bytes).map_or(true, |b| b.expires <= now),
                    Err(_) => continue,
                }
            } else {
                // A temp file outside a write, which holds the lock.
                name.ends_with(".tmp")
            };
            if stale {
                let _ = tokio::fs::remove_file(entry.path()).await;
            }
        }
        Ok(())
    }
}

fn is_id(s: &str) -> bool {
    s.len() == 64 && s.bytes().all(|b| matches!(b, b'0'..=b'9' | b'a'..=b'f'))
}

pub async fn handle(store: &Store, request: Request<Body>, now: i64) -> std::io::Result<Response> {
    let path = request.uri().path();
    if path == "/" || path == "/v1/health" {
        return Ok(text(StatusCode::OK, "BoneCensor relay"));
    }

    let Some(id) = path.strip_prefix("/v1/box/").filter(|id| is_id(id)).map(str::to_owned) else {
        return Ok(text(StatusCode::NOT_FOUND, "not found"));
    };

    match *request.method() {
        Method::GET => {
            let since = since(request.uri().query());
            let Some(mailbox) = store.get(&id, now).await? else {
                return Ok(text(StatusCode::NOT_FOUND, "no message"));
            };
            if since.is_some_and(|since| mailbox.ts as f64 <= since) {
                return Ok(empty(StatusCode::NO_CONTENT));
            }
            let body = serde_json::json!({ "ts": mailbox.ts, "data": mailbox.data });
            Ok(respond(StatusCode::OK, "application/json", body.to_string()))
        }
        Method::PUT => put(store, request, &id, now).await,
        _ => Ok(text(StatusCode::METHOD_NOT_ALLOWED, "use GET or PUT")),
    }
}

/// `since` the way JavaScript's Number() reads it: missing or blank is 0, and
/// something that isn't a number means no filter.
fn since(query: Option<&str>) -> Option<f64> {
    let value = query
        .into_iter()
        .flat_map(|q| q.split('&'))
        .find_map(|pair| pair.strip_prefix("since="))
        .unwrap_or("")
        .trim();
    if value.is_empty() { Some(0.0) } else { value.parse::<f64>().ok().filter(|n| n.is_finite()) }
}

async fn put(store: &Store, request: Request<Body>, id: &str, now: i64) -> std::io::Result<Response> {
    let length = request
        .headers()
        .get(header::CONTENT_LENGTH)
        .and_then(|v| v.to_str().ok()?.parse::<u64>().ok())
        .unwrap_or(0);
    if length > MAX_BODY as u64 {
        return Ok(text(StatusCode::PAYLOAD_TOO_LARGE, "too large"));
    }
    let Ok(raw) = to_bytes(request.into_body(), MAX_BODY).await else {
        return Ok(text(StatusCode::PAYLOAD_TOO_LARGE, "too large"));
    };
    let Ok(body) = serde_json::from_slice::<Value>(&raw) else {
        return Ok(text(StatusCode::BAD_REQUEST, "body must be JSON"));
    };

    let field = |name: &str| body.get(name).and_then(Value::as_str);
    let key = field("key").unwrap_or("");
    let key_bytes = from_base64(field("key"));
    let sig_bytes = from_base64(field("sig"));
    let data_bytes = from_base64(field("data"));
    let (Some(Ok(public)), Some(Ok(sig)), Some(data)) = (
        key_bytes.map(|k| <[u8; 32]>::try_from(k.as_slice())),
        sig_bytes.map(|s| <[u8; 64]>::try_from(s.as_slice())),
        data_bytes.filter(|d| !d.is_empty()),
    ) else {
        return Ok(text(
            StatusCode::BAD_REQUEST,
            "key, data and sig must be base64: a 32-byte key and a 64-byte signature",
        ));
    };
    if data.len() > MAX_DATA {
        return Ok(text(StatusCode::PAYLOAD_TOO_LARGE, "message too large"));
    }
    let Some(ts) = body.get("ts").and_then(safe_integer).filter(|&ts| ts > 0 && ts <= now + MAX_FUTURE_MS) else {
        return Ok(text(StatusCode::BAD_REQUEST, "bad ts"));
    };

    let _guard = store.lock(id).lock().await;
    if let Some(mailbox) = store.get(id, now).await? {
        if mailbox.key != key {
            return Ok(text(StatusCode::FORBIDDEN, "this mailbox belongs to another key"));
        }
        if ts <= mailbox.ts {
            return Ok(text(StatusCode::CONFLICT, "a newer message is already here"));
        }
    }

    let valid = VerifyingKey::from_bytes(&public)
        .is_ok_and(|k| k.verify_strict(&signed_bytes(id, ts, &data), &Signature::from_bytes(&sig)).is_ok());
    if !valid {
        return Ok(text(StatusCode::FORBIDDEN, "bad signature"));
    }

    let data = field("data").unwrap_or_default().to_owned();
    let mailbox = Mailbox { key: key.to_owned(), ts, data, expires: now + TTL_SECONDS * 1000 };
    store.put(id, &mailbox).await?;
    Ok(empty(StatusCode::NO_CONTENT))
}

pub fn signed_bytes(id: &str, ts: i64, data: &[u8]) -> Vec<u8> {
    let mut all = format!("bcrelay1\n{id}\n{ts}\n").into_bytes();
    all.extend_from_slice(data);
    all
}

/// An integer JavaScript can hold exactly, written as 1000 or 1000.0.
fn safe_integer(v: &Value) -> Option<i64> {
    let n = v.as_number()?;
    let i = match n.as_i64() {
        Some(i) => i,
        None => {
            let f = n.as_f64()?;
            if f.fract() != 0.0 || f.abs() > MAX_SAFE_INTEGER as f64 {
                return None;
            }
            f as i64
        }
    };
    (i.abs() <= MAX_SAFE_INTEGER).then_some(i)
}

fn from_base64(s: Option<&str>) -> Option<Vec<u8>> {
    BASE64.decode(s?).ok()
}

pub fn text(status: StatusCode, body: &'static str) -> Response {
    respond(status, "text/plain; charset=utf-8", body.to_owned())
}

fn respond(status: StatusCode, content_type: &'static str, body: String) -> Response {
    let mut response = empty(status);
    *response.body_mut() = Body::from(body);
    response.headers_mut().insert(header::CONTENT_TYPE, HeaderValue::from_static(content_type));
    response
}

fn empty(status: StatusCode) -> Response {
    let mut response = Response::new(Body::empty());
    *response.status_mut() = status;
    response.headers_mut().insert(header::CACHE_CONTROL, HeaderValue::from_static("no-store"));
    response
}

#[cfg(test)]
mod tests {
    use super::*;
    use ed25519_dalek::{Signer, SigningKey};
    use std::sync::Arc;
    use std::sync::atomic::{AtomicUsize, Ordering};

    const ID: &str = "abababababababababababababababababababababababababababababababab";
    const NOW: i64 = 10_000;

    async fn store() -> Store {
        static N: AtomicUsize = AtomicUsize::new(0);
        let dir = std::env::temp_dir()
            .join(format!("bcrelay-test-{}-{}", std::process::id(), N.fetch_add(1, Ordering::Relaxed)));
        let _ = std::fs::remove_dir_all(&dir);
        Store::open(dir).await.unwrap()
    }

    fn key() -> SigningKey {
        SigningKey::generate(&mut rand_core::OsRng)
    }

    fn message(k: &SigningKey, ts: i64, data: &[u8], id: &str) -> String {
        let sig = k.sign(&signed_bytes(id, ts, data));
        serde_json::json!({
            "key": BASE64.encode(k.verifying_key().as_bytes()),
            "ts": ts,
            "data": BASE64.encode(data),
            "sig": BASE64.encode(sig.to_bytes()),
        })
        .to_string()
    }

    async fn request(store: &Store, method: &str, uri: &str, body: String) -> Response {
        let req = Request::builder().method(method).uri(uri).body(Body::from(body)).unwrap();
        handle(store, req, NOW).await.unwrap()
    }

    async fn put(store: &Store, body: String) -> StatusCode {
        request(store, "PUT", &format!("/v1/box/{ID}"), body).await.status()
    }

    async fn get(store: &Store, since: i64) -> Response {
        request(store, "GET", &format!("/v1/box/{ID}?since={since}"), String::new()).await
    }

    #[tokio::test]
    async fn a_signed_message_is_stored_and_read_back() {
        let s = store().await;
        let k = key();
        assert_eq!(put(&s, message(&k, 1000, &[1, 2, 3], ID)).await, StatusCode::NO_CONTENT);

        let res = get(&s, 0).await;
        assert_eq!(res.status(), StatusCode::OK);
        let body: Value = serde_json::from_slice(&to_bytes(res.into_body(), MAX_BODY).await.unwrap()).unwrap();
        assert_eq!(body, serde_json::json!({ "ts": 1000, "data": BASE64.encode([1, 2, 3]) }));
        assert_eq!(get(&s, 1000).await.status(), StatusCode::NO_CONTENT);
    }

    #[tokio::test]
    async fn an_empty_mailbox_is_404() {
        assert_eq!(get(&store().await, 0).await.status(), StatusCode::NOT_FOUND);
    }

    #[tokio::test]
    async fn only_the_first_key_can_write_to_a_mailbox() {
        let s = store().await;
        put(&s, message(&key(), 1000, &[1], ID)).await;
        assert_eq!(put(&s, message(&key(), 2000, &[1], ID)).await, StatusCode::FORBIDDEN);
    }

    #[tokio::test]
    async fn older_messages_and_bad_signatures_are_refused() {
        let s = store().await;
        let k = key();
        put(&s, message(&k, 2000, &[1], ID)).await;
        assert_eq!(put(&s, message(&k, 1500, &[1], ID)).await, StatusCode::CONFLICT);

        let mut forged: Value = serde_json::from_str(&message(&k, 3000, &[1], ID)).unwrap();
        forged["data"] = BASE64.encode([9, 9, 9]).into();
        assert_eq!(put(&s, forged.to_string()).await, StatusCode::FORBIDDEN);

        // Signed for another mailbox.
        assert_eq!(put(&s, message(&k, 4000, &[1], &"cd".repeat(32))).await, StatusCode::FORBIDDEN);
    }

    #[tokio::test]
    async fn bad_ids_bodies_and_far_future_times_are_refused() {
        let s = store().await;
        let k = key();
        assert_eq!(request(&s, "GET", "/v1/box/nothex", String::new()).await.status(), StatusCode::NOT_FOUND);
        assert_eq!(put(&s, "not json".into()).await, StatusCode::BAD_REQUEST);
        assert_eq!(put(&s, message(&k, NOW + 2 * MAX_FUTURE_MS, &[1], ID)).await, StatusCode::BAD_REQUEST);
    }

    #[tokio::test(flavor = "multi_thread", worker_threads = 10)]
    async fn overlapping_writes_keep_the_newest() {
        let s = Arc::new(store().await);
        let k = key();
        let data = vec![7u8; 200 * 1024];
        for round in 0..10 {
            let t0 = 1000 + round * 100;
            let start = Arc::new(tokio::sync::Barrier::new(10));
            let writes: Vec<_> = (0..10)
                .rev()
                .map(|i| {
                    let (s, start, body) = (s.clone(), start.clone(), message(&k, t0 + i, &data, ID));
                    tokio::spawn(async move {
                        start.wait().await;
                        put(&s, body).await
                    })
                })
                .collect();
            for w in writes {
                let status = w.await.unwrap();
                assert!(status == StatusCode::NO_CONTENT || status == StatusCode::CONFLICT, "{status}");
            }
            assert_eq!(get(&s, t0 + 8).await.status(), StatusCode::OK, "round {round}");
        }
    }

    #[tokio::test]
    async fn expired_mailboxes_are_gone_and_swept() {
        let s = store().await;
        put(&s, message(&key(), 1000, &[1], ID)).await;
        let later = NOW + TTL_SECONDS * 1000;
        assert!(s.get(ID, later).await.unwrap().is_none());
        s.sweep(later).await.unwrap();
        assert!(!s.path(ID).exists());
    }
}
