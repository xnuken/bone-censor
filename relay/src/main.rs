//! The BoneCensor relay, a small server with mailboxes as files in DATA_DIR.
//! See README.md. Put it behind a reverse proxy that does TLS (Caddy,
//! nginx, ...), and set TRUST_PROXY=1 there so rate limits see the player's
//! address rather than the proxy's.

mod relay;

use std::collections::HashMap;
use std::net::SocketAddr;
use std::sync::{Arc, Mutex};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use axum::Router;
use axum::body::Body;
use axum::extract::{ConnectInfo, State};
use axum::http::{HeaderValue, Request, StatusCode, header};
use axum::response::Response;

use relay::Store;

struct Relay {
    store: Store,
    trust_proxy: bool,
    /// Requests a minute from one address. A player checks every 5 seconds
    /// by default, and at most every 2.
    rate_limit: u32,
    hits: Mutex<HashMap<String, u32>>,
}

fn env<T: std::str::FromStr>(name: &str, default: T) -> T {
    match std::env::var(name) {
        Ok(v) => v.parse().unwrap_or_else(|_| panic!("{name} is not valid: {v}")),
        Err(_) => default,
    }
}

fn now() -> i64 {
    SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |d| d.as_millis() as i64)
}

#[tokio::main]
async fn main() -> std::io::Result<()> {
    let port: u16 = env("PORT", 8080);
    let data_dir: String = env("DATA_DIR", "./data".to_owned());
    let relay = Arc::new(Relay {
        store: Store::open(&data_dir).await?,
        trust_proxy: env("TRUST_PROXY", "0".to_owned()) == "1",
        rate_limit: env("RATE_LIMIT", 60),
        hits: Mutex::new(HashMap::new()),
    });

    let sweeper = relay.clone();
    tokio::spawn(async move {
        let mut every = tokio::time::interval(Duration::from_secs(3600));
        loop {
            every.tick().await;
            if let Err(e) = sweeper.store.sweep(now()).await {
                eprintln!("sweep: {e}");
            }
        }
    });

    let clearer = relay.clone();
    tokio::spawn(async move {
        let mut every = tokio::time::interval(Duration::from_secs(60));
        loop {
            every.tick().await;
            clearer.hits.lock().unwrap().clear();
        }
    });

    let app = Router::new().fallback(serve).with_state(relay);
    let listener = tokio::net::TcpListener::bind(("0.0.0.0", port)).await?;
    println!("BoneCensor relay on :{port}, mailboxes in {data_dir}");
    axum::serve(listener, app.into_make_service_with_connect_info::<SocketAddr>())
        .with_graceful_shutdown(shutdown())
        .await
}

async fn serve(
    State(relay): State<Arc<Relay>>,
    ConnectInfo(peer): ConnectInfo<SocketAddr>,
    request: Request<Body>,
) -> Response {
    if limited(&relay, &request, peer) {
        let mut res = relay::text(StatusCode::TOO_MANY_REQUESTS, "slow down");
        res.headers_mut().insert(header::RETRY_AFTER, HeaderValue::from_static("60"));
        return res;
    }
    match relay::handle(&relay.store, request, now()).await {
        Ok(response) => response,
        Err(e) => {
            eprintln!("{e}");
            relay::text(StatusCode::INTERNAL_SERVER_ERROR, "relay error")
        }
    }
}

fn limited(relay: &Relay, request: &Request<Body>, peer: SocketAddr) -> bool {
    let forwarded = relay
        .trust_proxy
        .then(|| request.headers().get("x-forwarded-for")?.to_str().ok()?.split(',').next())
        .flatten()
        .map(str::trim)
        .filter(|s| !s.is_empty());
    let ip = forwarded.map_or_else(|| peer.ip().to_string(), str::to_owned);
    let mut hits = relay.hits.lock().unwrap();
    let n = hits.entry(ip).or_insert(0);
    *n += 1;
    *n > relay.rate_limit
}

/// Ctrl+C, or SIGTERM from `docker stop`.
async fn shutdown() {
    let ctrl_c = tokio::signal::ctrl_c();
    #[cfg(unix)]
    {
        let mut term = tokio::signal::unix::signal(tokio::signal::unix::SignalKind::terminate()).unwrap();
        tokio::select! { _ = ctrl_c => {}, _ = term.recv() => {} }
    }
    #[cfg(not(unix))]
    let _ = ctrl_c.await;
}
