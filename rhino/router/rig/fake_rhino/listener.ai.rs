use std::io;
use std::net::{Ipv4Addr, Ipv6Addr, SocketAddr, TcpListener, TcpStream};
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::thread::{self, JoinHandle};
use std::time::Duration;

const ACCEPT_RETRY: Duration = Duration::from_millis(5);
const WAKE_TIMEOUT: Duration = Duration::from_secs(1);

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Family {
    V4,
    V6,
}

pub type Handler = Arc<dyn Fn(TcpStream, Family, &AtomicBool) + Send + Sync>;

pub struct Sockets {
    v4: TcpListener,
    v6: Option<TcpListener>,
    port: u16,
}

impl Sockets {
    pub fn bind(port: u16) -> io::Result<Sockets> {
        let v4 = TcpListener::bind((Ipv4Addr::LOCALHOST, port))?;
        let port = v4.local_addr()?.port();
        let v6 = TcpListener::bind((Ipv6Addr::LOCALHOST, port)).ok();
        Ok(Sockets { v4, v6, port })
    }

    pub fn port(&self) -> u16 {
        self.port
    }
}

pub struct Running {
    stopped: Arc<AtomicBool>,
    accepting: Vec<(SocketAddr, JoinHandle<()>)>,
}

impl Running {
    pub fn start(sockets: Sockets, handler: &Handler) -> io::Result<Running> {
        let stopped = Arc::new(AtomicBool::new(false));
        let mut accepting = Vec::new();
        for (socket, family) in [(Some(sockets.v4), Family::V4), (sockets.v6, Family::V6)] {
            let Some(socket) = socket else {
                continue;
            };
            let address = socket.local_addr()?;
            let stopped = Arc::clone(&stopped);
            let handler = Arc::clone(handler);
            let name = format!("accept-{}-{family:?}", sockets.port);
            accepting.push((address, thread::Builder::new().name(name).spawn(move || accept(&socket, family, &stopped, &handler))?));
        }
        Ok(Running { stopped, accepting })
    }

    pub fn stop(self) {
        self.stopped.store(true, Ordering::SeqCst);
        for (address, thread) in self.accepting {
            // A blocking accept returns only for a connection, so one wakes it to see the flag and drop the socket.
            if TcpStream::connect_timeout(&address, WAKE_TIMEOUT).is_ok() {
                let _ = thread.join();
            }
        }
    }
}

fn accept(socket: &TcpListener, family: Family, stopped: &Arc<AtomicBool>, handler: &Handler) {
    for stream in socket.incoming() {
        if stopped.load(Ordering::SeqCst) {
            return;
        }
        let Ok(stream) = stream else {
            thread::sleep(ACCEPT_RETRY);
            continue;
        };
        let handler = Arc::clone(handler);
        let stopped = Arc::clone(stopped);
        let _detached = thread::Builder::new().name("request".to_owned()).spawn(move || handler(stream, family, &stopped));
    }
}
