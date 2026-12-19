use std::thread;
use std::time::Duration;

use crate::domain::facts::PortState;
use crate::domain::ids::{Listener, Port};
use crate::infra::platform;

const PROBE_TIMEOUT: Duration = Duration::from_millis(500);
const CONCURRENT_PROBES: usize = 16;

pub(super) fn listeners(listeners: &[Listener]) -> Vec<PortState> {
    let mut states = Vec::with_capacity(listeners.len());
    for batch in listeners.chunks(CONCURRENT_PROBES) {
        thread::scope(|scope| {
            let probes: Vec<_> = batch
                .iter()
                .map(|&listener| {
                    thread::Builder::new().name("port-probe".to_owned()).spawn_scoped(scope, move || platform::probe_listener(listener, PROBE_TIMEOUT))
                })
                .collect();
            for (probe, &listener) in probes.into_iter().zip(batch) {
                states.push(match probe {
                    Ok(handle) => handle.join().unwrap_or(PortState::Inconclusive),
                    Err(_) => platform::probe_listener(listener, PROBE_TIMEOUT),
                });
            }
        });
    }
    states
}

pub(super) fn listener(listener: Listener) -> PortState {
    platform::probe_listener(listener, PROBE_TIMEOUT)
}

pub(super) fn port(port: Port) -> PortState {
    platform::probe_port(port, PROBE_TIMEOUT)
}
