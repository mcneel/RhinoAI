use std::net::{Ipv4Addr, TcpListener, TcpStream};
use std::time::Duration;

use super::error::{RigError, RigResult};

const PROBE: Duration = Duration::from_millis(200);
const MAX_QUEUED: usize = 4096;

pub fn closed_port() -> RigResult<u16> {
    let listener = TcpListener::bind((Ipv4Addr::LOCALHOST, 0))?;
    Ok(listener.local_addr()?.port())
}

#[derive(Debug)]
pub struct Blackhole {
    port: u16,
    _listener: TcpListener,
    _queued: Vec<TcpStream>,
}

impl Blackhole {
    pub fn open() -> RigResult<Blackhole> {
        let listener = TcpListener::bind((Ipv4Addr::LOCALHOST, 0))?;
        let address = listener.local_addr()?;
        let mut queued = Vec::new();
        while queued.len() < MAX_QUEUED {
            match TcpStream::connect_timeout(&address, PROBE) {
                Ok(stream) => queued.push(stream),
                Err(_) => return Ok(Blackhole { port: address.port(), _listener: listener, _queued: queued }),
            }
        }
        Err(RigError::new(format!("the accept queue of port {} never filled", address.port())))
    }

    pub fn port(&self) -> u16 {
        self.port
    }
}
