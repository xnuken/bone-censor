//! The relay itself. It is a set of mailboxes (protocol v2):
//!
//!   PUT /v2/box/<id>              store the latest message
//!   GET /v2/box/<id>?since=<ts>   200 with it if newer than ts, 204 if not,
//!                                 404 "no message" if there's none
//!
//! Each mailbox belongs to one Ed25519 key: its id is
//!   lowercase hex of SHA-256(UTF-8 "bcrelay2-box\n" followed by the 32 key bytes)
//! so only that key's signed writes are stored there, and nobody can claim a
//! mailbox that isn't theirs, even an empty or expired one. The plugin
//! derives the key from a pairing secret (with the controller's own key, for
//! the mailbox codes go in), and encrypts the message with another key
//! derived from the secret, so the relay can't read it or tell who it
//! belongs to. Each write must be newer than the one it replaces. Messages
//! expire after TTL_SECONDS.
//!
//! One address (an IPv4 address, or an IPv6 /64) can make at most
//! MAX_BOXES_PER_ADDRESS new mailboxes in TTL_SECONDS, so nobody can fill the
//! relay alone and lock everyone else out of making new ones.
//!
//! A PUT body is JSON: { key, ts, data, sig }, with key (Ed25519 public key,
//! 32 bytes), data and sig (64 bytes) in base64, and ts the message's issue
//! time in Unix milliseconds. sig covers
//!   UTF-8 "bcrelay2\n<id>\n<ts>\n" followed by the bytes of data.
//!
//! /v1/ (the first protocol, where the first write fixed a mailbox's key) is
//! gone, and answers 410.
//!
//!   GET /v2/health                200 with what the relay is and how it's
//!                                 doing, 503 when it can't save messages
//!
//! The health answer is JSON: { service: "bonecensor-relay", protocol: 2,
//! version, build, uptime, storage, full }. build is the release it was
//! built from (RELAY_BUILD at build time), or null; uptime is in seconds;
//! storage is "ok" or "failing"; full means new mailboxes are refused (old
//! ones still update). The plugin shows it, and refuses a relay whose
//! protocol isn't its own.
//!
//! Mailboxes are files in the data directory, `<id>.json`, holding
//! { key, ts, data, expires } with expires in Unix milliseconds.

use std::collections::HashMap;
use std::hash::{BuildHasher, RandomState};
use std::io::ErrorKind;
use std::path::PathBuf;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::time::Instant;

use axum::body::{Body, to_bytes};
use axum::http::{HeaderValue, Method, Request, StatusCode, header};
use axum::response::Response;
use base64::Engine;
use base64::engine::general_purpose::STANDARD as BASE64;
use ed25519_dalek::{Signature, VerifyingKey};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use sha2::{Digest, Sha256};
use tokio::sync::Mutex;

/// The live control protocol this relay speaks: the /v2/ paths.
pub const PROTOCOL: u32 = 2;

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
    /// Mailbox files on disk, expired ones included until a sweep.
    count: AtomicUsize,
    /// Most mailboxes kept at once, so nobody can fill the disk.
    max: usize,
    /// When each address made each mailbox it made in the last TTL_SECONDS,
    /// at most per_address of them. Addresses are kept as keyed hashes, with
    /// a key made at startup, and only in memory.
    made: std::sync::Mutex<HashMap<u64, Vec<i64>>>,
    hasher: RandomState,
    per_address: usize,
    started: Instant,
}

/// What became of a write.
pub enum Stored {
    Yes,
    /// It would be a new mailbox, and the relay holds its most.
    Full,
    /// It would be a new mailbox, and this address made its most lately.
    TooMany,
}

impl Store {
    pub async fn open(dir: impl Into<PathBuf>, max: usize, per_address: usize) -> std::io::Result<Store> {
        let dir = dir.into();
        tokio::fs::create_dir_all(&dir).await?;
        let mut count = 0;
        let mut entries = tokio::fs::read_dir(&dir).await?;
        while let Some(entry) = entries.next_entry().await? {
            if entry.file_name().to_str().is_some_and(is_mailbox_file) {
                count += 1;
            }
        }
        Ok(Store {
            dir,
            locks: (0..256).map(|_| Mutex::new(())).collect(),
            count: AtomicUsize::new(count),
            max,
            made: std::sync::Mutex::new(HashMap::new()),
            hasher: RandomState::new(),
            per_address,
            started: Instant::now(),
        })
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

    /// Counts a new mailbox `client` makes at `now`, unless it already made
    /// its most in the last TTL_SECONDS. The hash of the address it's kept
    /// under, or None.
    fn reserve_for(&self, client: &str, now: i64) -> Option<u64> {
        let who = self.hasher.hash_one(client);
        let mut made = self.made.lock().unwrap();
        let times = made.entry(who).or_default();
        times.retain(|&t| t > now - TTL_SECONDS * 1000);
        if times.len() >= self.per_address {
            return None;
        }
        times.push(now);
        Some(who)
    }

    fn unreserve(&self, who: u64, now: i64) {
        if let Some(times) = self.made.lock().unwrap().get_mut(&who) {
            if let Some(at) = times.iter().rposition(|&t| t == now) {
                times.remove(at);
            }
        }
    }

    /// Call with the mailbox's lock held. Writes nothing unless it says Yes.
    async fn put(&self, id: &str, mailbox: &Mailbox, client: &str, now: i64) -> std::io::Result<Stored> {
        let file = self.path(id);
        let new = !tokio::fs::try_exists(&file).await?;
        let mut who = None;
        if new {
            if self.full() {
                return Ok(Stored::Full);
            }
            let Some(w) = self.reserve_for(client, now) else { return Ok(Stored::TooMany) };
            who = Some(w);
            let reserved = self.count.try_update(Ordering::SeqCst, Ordering::SeqCst, |n| (n < self.max).then_some(n + 1));
            if reserved.is_err() {
                self.unreserve(w, now);
                return Ok(Stored::Full);
            }
        }
        let tmp = self.dir.join(format!("{id}.json.tmp"));
        let written = match tokio::fs::write(&tmp, serde_json::to_vec(mailbox)?).await {
            Ok(()) => tokio::fs::rename(&tmp, &file).await,
            Err(e) => Err(e),
        };
        if written.is_err() {
            if let Some(w) = who {
                self.count.fetch_sub(1, Ordering::SeqCst);
                self.unreserve(w, now);
            }
        }
        written.map(|()| Stored::Yes)
    }

    /// Whether the data directory still takes writes (a full disk, a
    /// read-only mount, changed permissions), tried with a small file of its
    /// own that sweeps and counts skip.
    async fn writable(&self) -> bool {
        tokio::fs::write(self.dir.join(".health"), b"ok").await.is_ok()
    }

    /// No room for another mailbox until a sweep frees some.
    fn full(&self) -> bool {
        self.count.load(Ordering::SeqCst) >= self.max
    }

    /// Deletes expired mailboxes, and anything a crash left half-written, and
    /// forgets addresses that made no mailbox lately.
    pub async fn sweep(&self, now: i64) -> std::io::Result<()> {
        self.made.lock().unwrap().retain(|_, times| {
            times.retain(|&t| t > now - TTL_SECONDS * 1000);
            !times.is_empty()
        });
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
            if stale && tokio::fs::remove_file(entry.path()).await.is_ok() && is_mailbox_file(name) {
                self.count.fetch_sub(1, Ordering::SeqCst);
            }
        }
        Ok(())
    }
}

fn is_mailbox_file(name: &str) -> bool {
    name.strip_suffix(".json").is_some_and(is_id)
}

/// The id of the mailbox that `key` (32 bytes) owns.
pub fn box_id(key: &[u8]) -> String {
    let mut sha = Sha256::new();
    sha.update(b"bcrelay2-box\n");
    sha.update(key);
    sha.finalize().iter().map(|b| format!("{b:02x}")).collect()
}

fn is_id(s: &str) -> bool {
    s.len() == 64 && s.bytes().all(|b| matches!(b, b'0'..=b'9' | b'a'..=b'f'))
}

/// `client` is who sent it, as main.rs tells them apart: an IPv4 address or
/// an IPv6 /64.
pub async fn handle(store: &Store, request: Request<Body>, now: i64, client: &str) -> std::io::Result<Response> {
    let path = request.uri().path();
    if path == "/" || path == "/v1/health" {
        return Ok(text(StatusCode::OK, "BoneCensor relay"));
    }

    if path == "/v2/health" {
        return Ok(match *request.method() {
            Method::GET | Method::HEAD => health(store).await,
            _ => text(StatusCode::METHOD_NOT_ALLOWED, "use GET"),
        });
    }

    if path.starts_with("/v1/") {
        return Ok(text(StatusCode::GONE, "this relay only speaks live control v2: update BoneCensor"));
    }

    let Some(id) = path.strip_prefix("/v2/box/").filter(|id| is_id(id)).map(str::to_owned) else {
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
        Method::PUT => put(store, request, &id, now, client).await,
        _ => Ok(text(StatusCode::METHOD_NOT_ALLOWED, "use GET or PUT")),
    }
}

async fn health(store: &Store) -> Response {
    let storage = store.writable().await;
    let body = serde_json::json!({
        "service": "bonecensor-relay",
        "protocol": PROTOCOL,
        "version": env!("CARGO_PKG_VERSION"),
        "build": option_env!("RELAY_BUILD").filter(|b| !b.is_empty()),
        "uptime": store.started.elapsed().as_secs(),
        "storage": if storage { "ok" } else { "failing" },
        "full": store.full(),
    });
    let status = if storage { StatusCode::OK } else { StatusCode::SERVICE_UNAVAILABLE };
    respond(status, "application/json", body.to_string())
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

async fn put(store: &Store, request: Request<Body>, id: &str, now: i64, client: &str) -> std::io::Result<Response> {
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

    if box_id(&public) != id {
        return Ok(text(StatusCode::FORBIDDEN, "this mailbox belongs to another key"));
    }

    let _guard = store.lock(id).lock().await;
    if let Some(mailbox) = store.get(id, now).await? {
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
    Ok(match store.put(id, &mailbox, client, now).await? {
        Stored::Yes => empty(StatusCode::NO_CONTENT),
        Stored::Full => text(StatusCode::INSUFFICIENT_STORAGE, "this relay is full; try again later"),
        Stored::TooMany => text(
            StatusCode::TOO_MANY_REQUESTS,
            "your address made too many new mailboxes on this relay this week; try again later",
        ),
    })
}

pub fn signed_bytes(id: &str, ts: i64, data: &[u8]) -> Vec<u8> {
    let mut all = format!("bcrelay2\n{id}\n{ts}\n").into_bytes();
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
    use std::sync::atomic::AtomicUsize;

    const NOW: i64 = 10_000;

    async fn store_with(max: usize) -> Store {
        store_limited(max, 1000).await
    }

    async fn store_limited(max: usize, per_address: usize) -> Store {
        static N: AtomicUsize = AtomicUsize::new(0);
        let dir = std::env::temp_dir()
            .join(format!("bcrelay-test-{}-{}", std::process::id(), N.fetch_add(1, Ordering::Relaxed)));
        let _ = std::fs::remove_dir_all(&dir);
        Store::open(dir, max, per_address).await.unwrap()
    }

    async fn store() -> Store {
        store_with(100).await
    }

    fn key() -> SigningKey {
        SigningKey::generate(&mut rand_core::OsRng)
    }

    fn id(k: &SigningKey) -> String {
        box_id(k.verifying_key().as_bytes())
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
        request_from(store, method, uri, body, "198.51.100.7").await
    }

    async fn request_from(store: &Store, method: &str, uri: &str, body: String, client: &str) -> Response {
        let req = Request::builder().method(method).uri(uri).body(Body::from(body)).unwrap();
        handle(store, req, NOW, client).await.unwrap()
    }

    async fn put_to(store: &Store, id: &str, body: String) -> StatusCode {
        request(store, "PUT", &format!("/v2/box/{id}"), body).await.status()
    }

    async fn put(store: &Store, k: &SigningKey, ts: i64, data: &[u8]) -> StatusCode {
        put_to(store, &id(k), message(k, ts, data, &id(k))).await
    }

    async fn get(store: &Store, id: &str, since: i64) -> Response {
        request(store, "GET", &format!("/v2/box/{id}?since={since}"), String::new()).await
    }

    /// The same vector is in the plugin's LiveControlTests.
    #[test]
    fn a_mailbox_id_is_a_hash_of_its_key() {
        let key: Vec<u8> = (0..32).collect();
        assert_eq!(box_id(&key), "c2c79355ff4c81434f468dbbef945e13475dfecfa61e45306d979a0b2532173b");
    }

    #[tokio::test]
    async fn a_signed_message_is_stored_and_read_back() {
        let s = store().await;
        let k = key();
        assert_eq!(put(&s, &k, 1000, &[1, 2, 3]).await, StatusCode::NO_CONTENT);

        let res = get(&s, &id(&k), 0).await;
        assert_eq!(res.status(), StatusCode::OK);
        let body: Value = serde_json::from_slice(&to_bytes(res.into_body(), MAX_BODY).await.unwrap()).unwrap();
        assert_eq!(body, serde_json::json!({ "ts": 1000, "data": BASE64.encode([1, 2, 3]) }));
        assert_eq!(get(&s, &id(&k), 1000).await.status(), StatusCode::NO_CONTENT);
    }

    #[tokio::test]
    async fn an_empty_mailbox_is_404() {
        assert_eq!(get(&store().await, &id(&key()), 0).await.status(), StatusCode::NOT_FOUND);
    }

    #[tokio::test]
    async fn only_the_key_a_mailbox_is_named_after_can_write_to_it() {
        let s = store().await;
        let (owner, other) = (key(), key());
        // Not even first, into an empty mailbox.
        assert_eq!(put_to(&s, &id(&owner), message(&other, 1000, &[1], &id(&owner))).await, StatusCode::FORBIDDEN);
        assert_eq!(put(&s, &owner, 1000, &[1]).await, StatusCode::NO_CONTENT);
        assert_eq!(put_to(&s, &id(&owner), message(&other, 2000, &[1], &id(&owner))).await, StatusCode::FORBIDDEN);
    }

    #[tokio::test]
    async fn older_messages_and_bad_signatures_are_refused() {
        let s = store().await;
        let k = key();
        put(&s, &k, 2000, &[1]).await;
        assert_eq!(put(&s, &k, 1500, &[1]).await, StatusCode::CONFLICT);

        let mut forged: Value = serde_json::from_str(&message(&k, 3000, &[1], &id(&k))).unwrap();
        forged["data"] = BASE64.encode([9, 9, 9]).into();
        assert_eq!(put_to(&s, &id(&k), forged.to_string()).await, StatusCode::FORBIDDEN);

        // Signed for another mailbox.
        assert_eq!(put_to(&s, &id(&k), message(&k, 4000, &[1], &"cd".repeat(32))).await, StatusCode::FORBIDDEN);
    }

    #[tokio::test]
    async fn bad_ids_bodies_and_far_future_times_are_refused() {
        let s = store().await;
        let k = key();
        assert_eq!(request(&s, "GET", "/v2/box/nothex", String::new()).await.status(), StatusCode::NOT_FOUND);
        assert_eq!(put_to(&s, &id(&k), "not json".into()).await, StatusCode::BAD_REQUEST);
        assert_eq!(put(&s, &k, NOW + 2 * MAX_FUTURE_MS, &[1]).await, StatusCode::BAD_REQUEST);
    }

    async fn health_of(s: &Store) -> (StatusCode, Value) {
        let res = request(s, "GET", "/v2/health", String::new()).await;
        let status = res.status();
        let body = to_bytes(res.into_body(), MAX_BODY).await.unwrap();
        (status, serde_json::from_slice(&body).unwrap())
    }

    #[tokio::test]
    async fn health_says_what_the_relay_is_and_whether_it_has_room() {
        let s = store_with(1).await;
        let (status, h) = health_of(&s).await;
        assert_eq!(status, StatusCode::OK);
        assert_eq!(h["service"], "bonecensor-relay");
        assert_eq!(h["protocol"], PROTOCOL);
        assert_eq!(h["version"], env!("CARGO_PKG_VERSION"));
        assert_eq!(h["storage"], "ok");
        assert_eq!(h["full"], false);

        put(&s, &key(), 1000, &[1]).await;
        assert_eq!(health_of(&s).await.1["full"], true);
        // The probe file isn't a mailbox.
        assert_eq!(Store::open(s.dir.clone(), 1, 1).await.unwrap().count.load(Ordering::SeqCst), 1);
    }

    #[tokio::test]
    async fn the_old_protocol_is_gone() {
        let s = store().await;
        let res = request(&s, "GET", &format!("/v1/box/{}", "ab".repeat(32)), String::new()).await;
        assert_eq!(res.status(), StatusCode::GONE);
    }

    #[tokio::test]
    async fn a_full_relay_refuses_new_mailboxes_but_updates_old_ones() {
        let s = store_with(2).await;
        let (a, b, c) = (key(), key(), key());
        assert_eq!(put(&s, &a, 1000, &[1]).await, StatusCode::NO_CONTENT);
        assert_eq!(put(&s, &b, 1000, &[1]).await, StatusCode::NO_CONTENT);
        assert_eq!(put(&s, &c, 1000, &[1]).await, StatusCode::INSUFFICIENT_STORAGE);
        assert_eq!(put(&s, &a, 2000, &[1]).await, StatusCode::NO_CONTENT);

        // Sweeping expired ones makes room, and a restart counts what's there.
        s.sweep(NOW + TTL_SECONDS * 1000).await.unwrap();
        assert_eq!(put(&s, &c, 3000, &[1]).await, StatusCode::NO_CONTENT);
        let reopened = Store::open(s.dir.clone(), 1, 1).await.unwrap();
        assert_eq!(put(&reopened, &a, 4000, &[1]).await, StatusCode::INSUFFICIENT_STORAGE);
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
                    let (s, start, body) = (s.clone(), start.clone(), message(&k, t0 + i, &data, &id(&k)));
                    let id = id(&k);
                    tokio::spawn(async move {
                        start.wait().await;
                        put_to(&s, &id, body).await
                    })
                })
                .collect();
            for w in writes {
                let status = w.await.unwrap();
                assert!(status == StatusCode::NO_CONTENT || status == StatusCode::CONFLICT, "{status}");
            }
            assert_eq!(get(&s, &id(&k), t0 + 8).await.status(), StatusCode::OK, "round {round}");
        }
    }

    #[tokio::test]
    async fn one_address_can_only_make_so_many_mailboxes() {
        let s = store_limited(100, 2).await;
        let put_from = |k: SigningKey, ts: i64, client: &'static str| {
            let s = &s;
            async move {
                let uri = format!("/v2/box/{}", id(&k));
                request_from(s, "PUT", &uri, message(&k, ts, &[1], &id(&k)), client).await.status()
            }
        };
        let (a, b, c) = (key(), key(), key());
        assert_eq!(put_from(a.clone(), 1000, "203.0.113.1").await, StatusCode::NO_CONTENT);
        assert_eq!(put_from(b.clone(), 1000, "203.0.113.1").await, StatusCode::NO_CONTENT);
        assert_eq!(put_from(c.clone(), 1000, "203.0.113.1").await, StatusCode::TOO_MANY_REQUESTS);
        // Updating the ones it has is fine, and others can still make theirs.
        assert_eq!(put_from(a.clone(), 2000, "203.0.113.1").await, StatusCode::NO_CONTENT);
        assert_eq!(put_from(c.clone(), 1000, "203.0.113.2").await, StatusCode::NO_CONTENT);
        assert_eq!(s.made.lock().unwrap().len(), 2);

        // A week on, the address may make more, and a sweep forgets it.
        s.sweep(NOW + TTL_SECONDS * 1000).await.unwrap();
        assert!(s.made.lock().unwrap().is_empty());
    }

    #[tokio::test]
    async fn expired_mailboxes_are_gone_and_swept() {
        let s = store().await;
        let k = key();
        put(&s, &k, 1000, &[1]).await;
        let later = NOW + TTL_SECONDS * 1000;
        assert!(s.get(&id(&k), later).await.unwrap().is_none());
        s.sweep(later).await.unwrap();
        assert!(!s.path(&id(&k)).exists());
    }
}
