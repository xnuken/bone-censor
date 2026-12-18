//! The BoneCensor relay, a small server with mailboxes as files in DATA_DIR.
//! See README.md. Put it behind a reverse proxy that does TLS (Caddy,
//! nginx, ...), and set TRUST_PROXY to the proxy's address there so rate
//! limits see the player's address rather than the proxy's.

mod relay;

use std::collections::HashMap;
use std::net::{IpAddr, SocketAddr};
use std::sync::{Arc, Mutex};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use axum::Router;
use axum::body::Body;
use axum::extract::{ConnectInfo, State};
use axum::http::{HeaderValue, Request, StatusCode, header};
use axum::response::Response;

use relay::Store;

/// Whose X-Forwarded-For header to believe.
#[derive(Debug, PartialEq)]
enum Trust {
    Nobody,
    /// Anyone who can reach the port: only safe if nothing but the proxy can.
    Anyone,
    /// Requests from these addresses only: the proxy's.
    Only(Vec<IpAddr>),
}

impl Trust {
    /// TRUST_PROXY: "0" or empty for nobody, "1" for anyone, or the proxy's
    /// addresses, separated by commas.
    fn parse(value: &str) -> Result<Trust, String> {
        match value.trim() {
            "" | "0" => Ok(Trust::Nobody),
            "1" => Ok(Trust::Anyone),
            list => list
                .split(',')
                .map(|a| a.trim().parse::<IpAddr>().map(|ip| ip.to_canonical()).map_err(|_| a.trim().to_owned()))
                .collect::<Result<Vec<_>, _>>()
                .map(Trust::Only)
                .map_err(|bad| format!("TRUST_PROXY: \"{bad}\" isn't 0, 1 or an IP address")),
        }
    }

    fn trusts(&self, peer: IpAddr) -> bool {
        match self {
            Trust::Nobody => false,
            Trust::Anyone => true,
            Trust::Only(proxies) => proxies.contains(&peer.to_canonical()),
        }
    }
}

struct Relay {
    store: Store,
    trust_proxy: Trust,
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
    let bind: IpAddr = env("BIND", IpAddr::from([0, 0, 0, 0]));
    let data_dir: String = env("DATA_DIR", "./data".to_owned());
    let trust_proxy = Trust::parse(&env("TRUST_PROXY", "0".to_owned())).unwrap_or_else(|e| panic!("{e}"));
    if trust_proxy == Trust::Anyone {
        eprintln!(
            "TRUST_PROXY=1 believes X-Forwarded-For from anyone who can reach port {port}. Unless only your \
             proxy can, set TRUST_PROXY to the proxy's address instead, or BIND to 127.0.0.1 if it runs here."
        );
    }
    let relay = Arc::new(Relay {
        store: Store::open(&data_dir, env("MAX_MAILBOXES", 10_000), env("MAX_BOXES_PER_ADDRESS", 200)).await?,
        trust_proxy,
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
    let listener = tokio::net::TcpListener::bind((bind, port)).await?;
    println!("BoneCensor relay on {}, mailboxes in {data_dir}", SocketAddr::new(bind, port));
    axum::serve(listener, app.into_make_service_with_connect_info::<SocketAddr>())
        .with_graceful_shutdown(shutdown())
        .await
}

async fn serve(
    State(relay): State<Arc<Relay>>,
    ConnectInfo(peer): ConnectInfo<SocketAddr>,
    request: Request<Body>,
) -> Response {
    let client = client(&relay, &request, peer);
    if limited(&relay, &client) {
        let mut res = relay::text(StatusCode::TOO_MANY_REQUESTS, "slow down");
        res.headers_mut().insert(header::RETRY_AFTER, HeaderValue::from_static("60"));
        return res;
    }
    match relay::handle(&relay.store, request, now(), &client).await {
        Ok(response) => response,
        Err(e) => {
            eprintln!("{e}");
            relay::text(StatusCode::INTERNAL_SERVER_ERROR, "relay error")
        }
    }
}

/// The player's address as our reverse proxy saw it: the LAST X-Forwarded-For
/// entry, the one the proxy added itself. Entries before it come from the
/// client and can be anything (nginx's `$proxy_add_x_forwarded_for` keeps them),
/// so taking the first one would let a client pick a new "address" for every
/// request and never hit the rate limit.
fn forwarded_client(request: &Request<Body>) -> Option<String> {
    let last_header = request.headers().get_all("x-forwarded-for").iter().next_back()?;
    let entry = last_header.to_str().ok()?.rsplit(',').next()?.trim();
    (!entry.is_empty()).then(|| entry.to_owned())
}

/// Who sent `request`, as limits count them: the address, from the proxy's
/// X-Forwarded-For entry when the request came from a proxy we trust.
fn client(relay: &Relay, request: &Request<Body>, peer: SocketAddr) -> String {
    let forwarded = relay.trust_proxy.trusts(peer.ip()).then(|| forwarded_client(request)).flatten();
    match forwarded {
        Some(f) => f.parse::<IpAddr>().map_or(f, address_group),
        None => address_group(peer.ip()),
    }
}

/// An IPv4 address as it is, an IPv6 address as its /64: one connection
/// usually has a whole /64 to pick addresses from, so each counting alone
/// would let one player pass as millions.
fn address_group(ip: IpAddr) -> String {
    match ip.to_canonical() {
        IpAddr::V4(v4) => v4.to_string(),
        IpAddr::V6(v6) => {
            let s = v6.segments();
            format!("{:x}:{:x}:{:x}:{:x}::/64", s[0], s[1], s[2], s[3])
        }
    }
}

fn limited(relay: &Relay, client: &str) -> bool {
    let mut hits = relay.hits.lock().unwrap();
    let n = hits.entry(client.to_owned()).or_insert(0);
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

#[cfg(test)]
mod tests {
    use super::{Trust, address_group, forwarded_client};
    use axum::body::Body;
    use axum::http::Request;
    use std::net::IpAddr;

    fn ip(s: &str) -> IpAddr {
        s.parse().unwrap()
    }

    #[test]
    fn ipv6_counts_by_its_64_and_mapped_ipv4_as_ipv4() {
        assert_eq!(address_group(ip("2001:db8:1:2:aaaa::1")), "2001:db8:1:2::/64");
        assert_eq!(address_group(ip("2001:db8:1:2:bbbb::9")), "2001:db8:1:2::/64");
        assert_eq!(address_group(ip("::ffff:198.51.100.20")), "198.51.100.20");
        assert_eq!(address_group(ip("198.51.100.20")), "198.51.100.20");
    }

    #[test]
    fn only_the_proxy_named_is_believed() {
        let only = Trust::parse("10.0.0.5, ::1").unwrap();
        assert!(only.trusts(ip("10.0.0.5")));
        assert!(only.trusts(ip("::ffff:10.0.0.5")));
        assert!(only.trusts(ip("::1")));
        assert!(!only.trusts(ip("203.0.113.7")));
        assert_eq!(Trust::parse("0").unwrap(), Trust::Nobody);
        assert_eq!(Trust::parse("1").unwrap(), Trust::Anyone);
        assert!(Trust::parse("10.0.0.5, proxy").is_err());
    }

    fn with_headers(values: &[&str]) -> Request<Body> {
        let mut b = Request::builder().uri("/v1/health");
        for v in values {
            b = b.header("x-forwarded-for", *v);
        }
        b.body(Body::empty()).unwrap()
    }

    #[test]
    fn proxy_added_entry_wins_over_client_supplied_ones() {
        // a client sent "203.0.113.7", nginx appended the real address
        assert_eq!(forwarded_client(&with_headers(&["203.0.113.7, 198.51.100.20"])).as_deref(), Some("198.51.100.20"));
        assert_eq!(forwarded_client(&with_headers(&["1.1.1.1,2.2.2.2 , 198.51.100.20 "])).as_deref(), Some("198.51.100.20"));
    }

    #[test]
    fn single_entry_and_separate_header_lines() {
        assert_eq!(forwarded_client(&with_headers(&["198.51.100.20"])).as_deref(), Some("198.51.100.20"));
        // a proxy that adds its own header line instead of extending the client's
        assert_eq!(forwarded_client(&with_headers(&["203.0.113.7", "198.51.100.20"])).as_deref(), Some("198.51.100.20"));
    }

    #[test]
    fn missing_or_empty_header_falls_back_to_peer() {
        assert_eq!(forwarded_client(&with_headers(&[])), None);
        assert_eq!(forwarded_client(&with_headers(&["203.0.113.7, "])), None);
    }
}
