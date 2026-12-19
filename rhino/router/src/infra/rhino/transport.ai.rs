use std::io::{ErrorKind, Read as _};
use std::net::SocketAddr;
use std::time::{Duration, Instant};

use ureq::config::Config;
use ureq::http::Uri;
use ureq::http::header::CONTENT_TYPE;
use ureq::unversioned::resolver::{ResolvedSocketAddrs, Resolver};
use ureq::unversioned::transport::{DefaultConnector, NextTimeout};
use ureq::{Agent, Body};

use super::MAX_RESPONSE_BYTES;
use super::reply::media_type;
use crate::cancel::deadline_after;
use crate::domain::ids::Port;
use crate::domain::plugin::PluginCallError;

const STATUS_BODY_BYTES: u64 = 64 * 1024;
const BUFFER_BYTES: usize = 16 * 1024;

#[derive(Clone, Debug)]
pub(super) struct Transport {
    agent: Agent,
}

pub(super) struct Reply {
    pub(super) status: u16,
    pub(super) content_type: Option<String>,
    pub(super) body: Vec<u8>,
}

impl Reply {
    fn is_host_mismatch(&self) -> bool {
        self.status == 404 && self.content_type.as_deref().is_some_and(|value| media_type(value).eq_ignore_ascii_case("text/html"))
    }
}

#[derive(Clone, Copy)]
enum Route {
    Ipv4,
    Ipv6,
}

impl Route {
    fn url(self, port: Port) -> String {
        match self {
            Route::Ipv4 => format!("http://127.0.0.1:{port}/"),
            Route::Ipv6 => format!("http://[::1]:{port}/"),
        }
    }

    fn host(self, port: Port) -> String {
        match self {
            Route::Ipv4 if cfg!(windows) => format!("localhost:{port}"),
            Route::Ipv4 => format!("127.0.0.1:{port}"),
            Route::Ipv6 => format!("localhost:{port}"),
        }
    }

    fn address(self, port: Port) -> String {
        match self {
            Route::Ipv4 => format!("127.0.0.1:{port}"),
            Route::Ipv6 => format!("[::1]:{port}"),
        }
    }
}

enum Failure {
    NothingListening(PluginCallError),
    Call(PluginCallError),
}

impl Failure {
    fn into_error(self) -> PluginCallError {
        match self {
            Failure::NothingListening(error) | Failure::Call(error) => error,
        }
    }
}

// Every URL names a loopback literal, so resolving is a parse; ureq's default resolver starts a thread per call to honour its timeout.
#[derive(Debug)]
struct Loopback;

impl Resolver for Loopback {
    fn resolve(&self, uri: &Uri, _: &Config, _: NextTimeout) -> Result<ResolvedSocketAddrs, ureq::Error> {
        let address = uri.authority().and_then(|authority| authority.as_str().parse::<SocketAddr>().ok()).ok_or(ureq::Error::HostNotFound)?;
        let mut addresses = self.empty();
        addresses.push(address);
        Ok(addresses)
    }
}

impl Transport {
    pub(super) fn new() -> Transport {
        let config = Agent::config_builder()
            .http_status_as_error(false)
            .proxy(None)
            .max_redirects(0)
            .max_redirects_will_error(false)
            .max_idle_connections(0)
            .max_idle_connections_per_host(0)
            .input_buffer_size(BUFFER_BYTES)
            .output_buffer_size(BUFFER_BYTES)
            .build();
        Transport { agent: Agent::with_parts(config, DefaultConnector::default(), Loopback) }
    }

    pub(super) fn post(&self, port: Port, request: &[u8], timeout: Duration) -> Result<Reply, PluginCallError> {
        let deadline = deadline_after(timeout);
        let first = self.attempt(Route::Ipv4, port, request, deadline, timeout);
        let try_ipv6 = match &first {
            Ok(reply) => reply.is_host_mismatch(),
            Err(Failure::NothingListening(_)) => true,
            Err(Failure::Call(_)) => false,
        };
        if cfg!(windows) || !try_ipv6 {
            return first.map_err(Failure::into_error);
        }
        match self.attempt(Route::Ipv6, port, request, deadline, timeout) {
            Err(Failure::NothingListening(_)) => first.map_err(Failure::into_error),
            second => second.map_err(Failure::into_error),
        }
    }

    fn attempt(&self, route: Route, port: Port, request: &[u8], deadline: Instant, timeout: Duration) -> Result<Reply, Failure> {
        let remaining = deadline.saturating_duration_since(Instant::now());
        if remaining.is_zero() {
            return Err(Failure::Call(PluginCallError::Timeout { after: timeout }));
        }
        let response = self
            .agent
            .post(route.url(port))
            .config()
            .timeout_global(Some(remaining))
            .build()
            .header("Host", route.host(port))
            .header("Accept", "application/json, text/event-stream")
            .header("Content-Type", "application/json; charset=utf-8")
            .header("Connection", "close")
            .send(request)
            .map_err(|error| failure(route, port, error, timeout))?;
        let status = response.status().as_u16();
        let content_type = response.headers().get(CONTENT_TYPE).and_then(|value| value.to_str().ok()).map(str::to_owned);
        let mut body = response.into_body();
        let body =
            if (200..=299).contains(&status) { read_reply(&mut body).map_err(|error| failure(route, port, error, timeout))? } else { read_excerpt(&mut body) };
        Ok(Reply { status, content_type, body })
    }
}

fn read_reply(body: &mut Body) -> Result<Vec<u8>, ureq::Error> {
    let limit = u64::try_from(MAX_RESPONSE_BYTES).unwrap_or(u64::MAX);
    if body.content_length().is_some_and(|declared| declared > limit) {
        return Err(ureq::Error::BodyExceedsLimit(limit));
    }
    body.with_config().limit(limit).read_to_vec()
}

fn read_excerpt(body: &mut Body) -> Vec<u8> {
    let mut excerpt = Vec::new();
    let _best_effort = body.as_reader().take(STATUS_BODY_BYTES).read_to_end(&mut excerpt);
    excerpt
}

fn failure(route: Route, port: Port, error: ureq::Error, timeout: Duration) -> Failure {
    match error {
        ureq::Error::Timeout(_) => Failure::Call(PluginCallError::Timeout { after: timeout }),
        ureq::Error::BodyExceedsLimit(_) => Failure::Call(PluginCallError::TooLarge { limit: MAX_RESPONSE_BYTES }),
        ureq::Error::Io(error) if error.kind() == ErrorKind::TimedOut => Failure::Call(PluginCallError::Timeout { after: timeout }),
        ureq::Error::Io(error) => {
            let connection = PluginCallError::Connection { detail: format!("{}: {error}", route.address(port)) };
            match error.kind() {
                ErrorKind::ConnectionRefused | ErrorKind::AddrNotAvailable | ErrorKind::NetworkUnreachable | ErrorKind::HostUnreachable => {
                    Failure::NothingListening(connection)
                }
                _ => Failure::Call(connection),
            }
        }
        other => Failure::Call(PluginCallError::Connection { detail: format!("{}: {other}", route.address(port)) }),
    }
}
