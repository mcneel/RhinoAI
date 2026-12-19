use std::fmt;
use std::num::{NonZeroU16, NonZeroU32};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

#[derive(Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord, Debug)]
pub struct Pid(NonZeroU32);

impl Pid {
    pub fn new(raw: u32) -> Result<Pid, IdError> {
        NonZeroU32::new(raw).map(Pid).ok_or(IdError::Pid(i64::from(raw)))
    }

    pub fn from_i64(raw: i64) -> Result<Pid, IdError> {
        u32::try_from(raw).ok().and_then(NonZeroU32::new).map(Pid).ok_or(IdError::Pid(raw))
    }

    pub fn get(self) -> u32 {
        self.0.get()
    }

    pub fn to_i64(self) -> i64 {
        i64::from(self.0.get())
    }
}

impl fmt::Display for Pid {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "{}", self.0)
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord, Debug)]
pub struct Port(NonZeroU16);

impl Port {
    pub fn new(raw: u16) -> Result<Port, IdError> {
        NonZeroU16::new(raw).map(Port).ok_or(IdError::Port(i64::from(raw)))
    }

    pub fn from_i64(raw: i64) -> Result<Port, IdError> {
        u16::try_from(raw).ok().and_then(NonZeroU16::new).map(Port).ok_or(IdError::Port(raw))
    }

    pub fn get(self) -> u16 {
        self.0.get()
    }

    pub fn to_i64(self) -> i64 {
        i64::from(self.0.get())
    }
}

impl fmt::Display for Port {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "{}", self.0)
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub struct ProcessStart(u64);

impl ProcessStart {
    pub fn from_raw(raw: u64) -> ProcessStart {
        ProcessStart(raw)
    }

    pub fn raw(self) -> u64 {
        self.0
    }

    pub fn to_db(self) -> i64 {
        i64::from_ne_bytes(self.0.to_ne_bytes())
    }

    pub fn from_db(stored: i64) -> ProcessStart {
        ProcessStart(u64::from_ne_bytes(stored.to_ne_bytes()))
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub struct ProcessIdentity {
    pub pid: Pid,
    pub start: ProcessStart,
}

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub struct Listener {
    pub pid: Pid,
    pub port: Port,
}

impl fmt::Display for Listener {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "pid {} port {}", self.pid, self.port)
    }
}

#[derive(Clone, PartialEq, Eq, Hash, PartialOrd, Ord, Debug)]
pub struct SlotId(String);

impl SlotId {
    pub const MAX_LEN: usize = 128;

    pub fn parse(raw: &str) -> Result<SlotId, IdError> {
        if raw.is_empty() {
            Err(IdError::SlotId(SlotIdProblem::Empty))
        } else if raw.len() > SlotId::MAX_LEN {
            Err(IdError::SlotId(SlotIdProblem::TooLong))
        } else if raw.chars().any(char::is_control) {
            Err(IdError::SlotId(SlotIdProblem::ControlCharacter))
        } else {
            Ok(SlotId(raw.to_owned()))
        }
    }

    pub fn as_str(&self) -> &str {
        &self.0
    }
}

impl fmt::Display for SlotId {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.0)
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord, Debug)]
pub struct UnixMillis(i64);

impl UnixMillis {
    pub fn now() -> UnixMillis {
        UnixMillis::from_system_time(SystemTime::now())
    }

    pub fn from_system_time(time: SystemTime) -> UnixMillis {
        match time.duration_since(UNIX_EPOCH) {
            Ok(after) => UnixMillis(i64::try_from(after.as_millis()).unwrap_or(i64::MAX)),
            Err(before) => UnixMillis(i64::try_from(before.duration().as_millis()).map_or(i64::MIN, |millis| -millis)),
        }
    }

    pub fn from_raw(raw: i64) -> UnixMillis {
        UnixMillis(raw)
    }

    pub fn raw(self) -> i64 {
        self.0
    }

    pub fn since(self, earlier: UnixMillis) -> Duration {
        Duration::from_millis(u64::try_from(self.0.saturating_sub(earlier.0)).unwrap_or(0))
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub enum SlotIdProblem {
    Empty,
    TooLong,
    ControlCharacter,
}

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub enum IdError {
    Pid(i64),
    Port(i64),
    SlotId(SlotIdProblem),
}

impl fmt::Display for IdError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            IdError::Pid(raw) => write!(f, "process id {raw} is outside 1 to {}", u32::MAX),
            IdError::Port(raw) => write!(f, "port {raw} is outside 1 to {}", u16::MAX),
            IdError::SlotId(SlotIdProblem::Empty) => f.write_str("slot id is empty"),
            IdError::SlotId(SlotIdProblem::TooLong) => write!(f, "slot id is longer than {} bytes", SlotId::MAX_LEN),
            IdError::SlotId(SlotIdProblem::ControlCharacter) => f.write_str("slot id contains a control character"),
        }
    }
}

impl std::error::Error for IdError {}

#[cfg(test)]
mod tests {
    use std::time::Duration;

    use super::{Pid, Port, ProcessStart, SlotId, UnixMillis};

    #[test]
    fn ids_reject_values_no_process_or_socket_can_have() {
        assert!(Pid::from_i64(0).is_err());
        assert!(Pid::from_i64(-4).is_err());
        assert!(Pid::from_i64(i64::from(u32::MAX) + 1).is_err());
        assert_eq!(Pid::from_i64(4).map(Pid::get), Ok(4));
        assert!(Port::from_i64(0).is_err());
        assert!(Port::from_i64(65_536).is_err());
        assert_eq!(Port::from_i64(10_600).map(Port::get), Ok(10_600));
    }

    #[test]
    fn slot_ids_are_short_printable_text() {
        assert!(SlotId::parse("aardvark").is_ok());
        assert!(SlotId::parse("").is_err());
        assert!(SlotId::parse("a\nb").is_err());
        assert!(SlotId::parse(&"x".repeat(SlotId::MAX_LEN + 1)).is_err());
    }

    #[test]
    fn process_start_survives_the_database_round_trip() {
        for raw in [0, 1, u64::MAX, 1 << 63] {
            assert_eq!(ProcessStart::from_db(ProcessStart::from_raw(raw).to_db()).raw(), raw);
        }
    }

    #[test]
    fn unix_millis_arithmetic_saturates() {
        let start = UnixMillis::from_raw(1_000);
        assert_eq!(UnixMillis::from_raw(4_000).since(start), Duration::from_secs(3));
        assert_eq!(start.since(UnixMillis::from_raw(4_000)), Duration::ZERO);
    }
}
