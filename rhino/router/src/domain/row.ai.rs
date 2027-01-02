use std::fmt;

use super::ids::{Listener, Pid, Port, SlotId, UnixMillis};
use super::slot::{Slot, SlotOrigin};
use super::text::{ID_CHARS, excerpt};
use super::version::SlotVersion;

#[derive(Clone, PartialEq, Debug)]
pub enum SqlValue {
    Null,
    Integer(i64),
    Real(f64),
    Text(String),
    Blob(Vec<u8>),
}

impl SqlValue {
    fn kind(&self) -> &'static str {
        match self {
            SqlValue::Null => "null",
            SqlValue::Integer(_) => "an integer",
            SqlValue::Real(_) => "a real",
            SqlValue::Text(_) => "text",
            SqlValue::Blob(_) => "a blob",
        }
    }
}

#[derive(Clone, PartialEq, Debug)]
pub struct RawRow {
    pub slot_id: SqlValue,
    pub version: SqlValue,
    pub port: SqlValue,
    pub pid: SqlValue,
    pub status: SqlValue,
    pub adopted: SqlValue,
    pub started_at: SqlValue,
    pub router_pid: SqlValue,
}

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub enum RowState {
    Launching { port: Option<Port> },
    Ready(Listener),
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub struct SlotRow {
    pub id: SlotId,
    pub version: SlotVersion,
    pub state: RowState,
    pub origin: SlotOrigin,
    pub started_at: UnixMillis,
    pub owner: Pid,
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub struct RowProblem {
    pub slot_id: Option<String>,
    pub column: &'static str,
    pub detail: String,
}

impl fmt::Display for RowProblem {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        let id = self.slot_id.as_deref().map_or_else(|| "?".into(), |id| excerpt(id, ID_CHARS));
        write!(f, "slots row '{id}', column {}: {}", self.column, self.detail)
    }
}

impl SlotRow {
    pub fn decode(raw: &RawRow) -> Result<SlotRow, RowProblem> {
        let named = match &raw.slot_id {
            SqlValue::Text(id) => Some(id.as_str()),
            _ => None,
        };
        let problem = |column: &'static str, detail: String| RowProblem { slot_id: named.map(str::to_owned), column, detail };
        let wrong = |column: &'static str, expected: &str, found: &SqlValue| problem(column, format!("expected {expected}, found {}", found.kind()));

        let id = match &raw.slot_id {
            SqlValue::Text(id) => SlotId::parse(id).map_err(|error| problem("slot_id", error.to_string()))?,
            other => return Err(wrong("slot_id", "text", other)),
        };
        let version = match &raw.version {
            SqlValue::Text(version) => {
                SlotVersion::parse(version).ok_or_else(|| problem("version", format!("'{}' is not a Rhino version", excerpt(version, ID_CHARS))))?
            }
            other => return Err(wrong("version", "text", other)),
        };
        let origin = match &raw.adopted {
            SqlValue::Integer(0) => SlotOrigin::Spawned,
            SqlValue::Integer(_) => SlotOrigin::Adopted,
            other => return Err(wrong("adopted", "an integer", other)),
        };
        let started_at = match &raw.started_at {
            SqlValue::Integer(millis) => UnixMillis::from_raw(*millis),
            other => return Err(wrong("started_at", "an integer", other)),
        };
        let owner = match &raw.router_pid {
            SqlValue::Integer(pid) => Pid::from_i64(*pid).map_err(|error| problem("router_pid", error.to_string()))?,
            other => return Err(wrong("router_pid", "an integer", other)),
        };
        let port = match &raw.port {
            SqlValue::Null => None,
            SqlValue::Integer(port) => Some(Port::from_i64(*port).map_err(|error| problem("port", error.to_string()))?),
            other => return Err(wrong("port", "an integer or null", other)),
        };
        let state = match &raw.status {
            SqlValue::Text(status) if status.eq_ignore_ascii_case("launching") => RowState::Launching { port },
            SqlValue::Text(status) if status.eq_ignore_ascii_case("ready") => {
                let pid = match &raw.pid {
                    SqlValue::Integer(pid) => Pid::from_i64(*pid).map_err(|error| problem("pid", error.to_string()))?,
                    other => return Err(wrong("pid", "an integer on a ready row", other)),
                };
                let port = port.ok_or_else(|| problem("port", "a ready row needs a port".to_owned()))?;
                RowState::Ready(Listener { pid, port })
            }
            SqlValue::Text(status) => return Err(problem("status", format!("unknown status '{}'", excerpt(status, ID_CHARS)))),
            other => return Err(wrong("status", "text", other)),
        };
        Ok(SlotRow { id, version, state, origin, started_at, owner })
    }

    pub fn ready(&self) -> Option<Slot> {
        match self.state {
            RowState::Ready(listener) => {
                Some(Slot { id: self.id.clone(), version: self.version.clone(), listener, origin: self.origin, owner: self.owner, started_at: self.started_at })
            }
            RowState::Launching { .. } => None,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::{RawRow, RowState, SlotRow, SqlValue};
    use crate::domain::slot::SlotOrigin;

    fn row(status: &str, pid: SqlValue, port: SqlValue) -> RawRow {
        RawRow {
            slot_id: SqlValue::Text("aardvark".to_owned()),
            version: SqlValue::Text("wip".to_owned()),
            port,
            pid,
            status: SqlValue::Text(status.to_owned()),
            adopted: SqlValue::Integer(1),
            started_at: SqlValue::Integer(5),
            router_pid: SqlValue::Integer(77),
        }
    }

    #[test]
    fn rows_written_by_the_csharp_router_decode() {
        let ready = SlotRow::decode(&row("READY", SqlValue::Integer(41), SqlValue::Integer(10_500))).unwrap();
        assert!(matches!(ready.state, RowState::Ready(listener) if listener.pid.get() == 41 && listener.port.get() == 10_500));
        assert_eq!(ready.origin, SlotOrigin::Adopted);
        assert_eq!(ready.version.as_str(), "WIP");
        let launching = SlotRow::decode(&row("launching", SqlValue::Null, SqlValue::Null)).unwrap();
        assert_eq!(launching.state, RowState::Launching { port: None });
        assert!(launching.ready().is_none());
    }

    #[test]
    fn rows_no_router_could_have_written_are_problems_not_panics() {
        assert!(SlotRow::decode(&row("ready", SqlValue::Null, SqlValue::Integer(10_500))).is_err());
        assert!(SlotRow::decode(&row("ready", SqlValue::Integer(41), SqlValue::Null)).is_err());
        assert!(SlotRow::decode(&row("closed", SqlValue::Null, SqlValue::Null)).is_err());
        assert!(SlotRow::decode(&row("ready", SqlValue::Integer(-1), SqlValue::Integer(10_500))).is_err());
        assert!(SlotRow::decode(&row("ready", SqlValue::Real(1.0), SqlValue::Integer(70_000))).is_err());
        let mut blob = row("ready", SqlValue::Integer(41), SqlValue::Integer(10_500));
        blob.slot_id = SqlValue::Blob(vec![0xff]);
        assert!(SlotRow::decode(&blob).unwrap_err().slot_id.is_none());
    }
}
