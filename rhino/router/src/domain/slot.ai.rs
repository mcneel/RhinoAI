use serde_json::{Map, Value};

use super::ids::{Listener, Pid, SlotId, UnixMillis};
use super::version::SlotVersion;

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub enum SlotOrigin {
    Spawned,
    Adopted,
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub struct Slot {
    pub id: SlotId,
    pub version: SlotVersion,
    pub listener: Listener,
    pub origin: SlotOrigin,
    pub owner: Pid,
    pub started_at: UnixMillis,
}

impl Slot {
    pub fn endpoint(&self) -> String {
        format!("http://localhost:{}", self.listener.port)
    }

    pub fn is_adopted(&self) -> bool {
        self.origin == SlotOrigin::Adopted
    }

    pub fn to_json(&self) -> Value {
        let mut object = Map::new();
        object.insert("slotId".to_owned(), Value::from(self.id.as_str()));
        object.insert("port".to_owned(), Value::from(self.listener.port.get()));
        object.insert("pid".to_owned(), Value::from(self.listener.pid.get()));
        object.insert("version".to_owned(), Value::from(self.version.as_str()));
        object.insert("adopted".to_owned(), Value::Bool(self.is_adopted()));
        object.insert("endpoint".to_owned(), Value::from(self.endpoint()));
        Value::Object(object)
    }
}

#[derive(Clone, PartialEq, Eq, Hash, Debug)]
pub enum SlotArg {
    Omitted,
    Named(String),
}

#[cfg(test)]
mod tests {
    use serde_json::json;

    use super::{Slot, SlotOrigin};
    use crate::domain::ids::{Listener, Pid, Port, SlotId, UnixMillis};
    use crate::domain::version::{RhinoVersion, SlotVersion};

    #[test]
    fn slot_serializes_to_the_agent_facing_shape() {
        let slot = Slot {
            id: SlotId::parse("aardvark").unwrap(),
            version: SlotVersion::Known(RhinoVersion::Nine),
            listener: Listener { pid: Pid::new(41_896).unwrap(), port: Port::new(10_600).unwrap() },
            origin: SlotOrigin::Spawned,
            owner: Pid::new(7).unwrap(),
            started_at: UnixMillis::from_raw(1),
        };
        let expected = json!({"slotId":"aardvark","port":10600,"pid":41896,"version":"9","adopted":false,"endpoint":"http://localhost:10600"});
        assert_eq!(slot.to_json(), expected);
    }
}
