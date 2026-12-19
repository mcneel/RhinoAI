use std::fmt;

use serde_json::{Map, Value};

use super::ids::{Listener, Pid, Port};
use super::text::{DETAIL_CHARS, JsonKind, excerpt};
use super::version::SlotVersion;

pub const FORMAT_VERSION: u64 = 1;

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub enum ListenerFileKind {
    Announcement,
    Departure,
}

impl ListenerFileKind {
    pub fn extension(self) -> &'static str {
        match self {
            ListenerFileKind::Announcement => "json",
            ListenerFileKind::Departure => "gone",
        }
    }

    pub fn file_name(self, listener: Listener) -> String {
        format!("{}-{}.{}", listener.pid, listener.port, self.extension())
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub struct ListenerFileName {
    pub kind: ListenerFileKind,
    pub listener: Option<Listener>,
}

impl ListenerFileName {
    pub fn parse(file_name: &str) -> Option<ListenerFileName> {
        let (stem, extension) = file_name.rsplit_once('.')?;
        let kind = [ListenerFileKind::Announcement, ListenerFileKind::Departure].into_iter().find(|kind| kind.extension() == extension)?;
        let listener = stem.split_once('-').and_then(|(pid, port)| {
            let pid = pid.parse::<u32>().ok().and_then(|raw| Pid::new(raw).ok())?;
            let port = port.parse::<u16>().ok().and_then(|raw| Port::new(raw).ok())?;
            Some(Listener { pid, port })
        });
        Some(ListenerFileName { kind, listener })
    }
}

#[derive(Clone, PartialEq, Eq, Hash, Debug)]
pub struct ListenerNotice {
    pub listener: Listener,
    pub version: SlotVersion,
}

impl ListenerNotice {
    pub fn parse(bytes: &[u8]) -> Result<ListenerNotice, ListenerFileError> {
        let value: Value = serde_json::from_slice(bytes).map_err(|error| ListenerFileError::NotJson { detail: error.to_string() })?;
        let Value::Object(object) = value else {
            return Err(ListenerFileError::NotAnObject { found: JsonKind::of(&value) });
        };
        match object.get("v") {
            None => {}
            Some(format) if format.as_u64() == Some(FORMAT_VERSION) => {}
            Some(format) => return Err(ListenerFileError::UnsupportedFormat { found: excerpt(&format.to_string(), DETAIL_CHARS).into_owned() }),
        }
        let pid = Pid::from_i64(integer(&object, "pid")?).map_err(|error| ListenerFileError::BadField { field: "pid", detail: error.to_string() })?;
        let port = Port::from_i64(integer(&object, "port")?).map_err(|error| ListenerFileError::BadField { field: "port", detail: error.to_string() })?;
        let version = match object.get("version") {
            None | Some(Value::Null) => return Err(ListenerFileError::MissingField { field: "version" }),
            Some(Value::String(raw)) => SlotVersion::parse(raw)
                .ok_or_else(|| ListenerFileError::BadField { field: "version", detail: format!("'{}' is not a Rhino version", excerpt(raw, DETAIL_CHARS)) })?,
            Some(other) => return Err(ListenerFileError::BadField { field: "version", detail: format!("expected a string, found {}", JsonKind::of(other)) }),
        };
        Ok(ListenerNotice { listener: Listener { pid, port }, version })
    }
}

fn integer(object: &Map<String, Value>, field: &'static str) -> Result<i64, ListenerFileError> {
    match object.get(field) {
        None | Some(Value::Null) => Err(ListenerFileError::MissingField { field }),
        Some(Value::Number(number)) => number
            .as_i64()
            .ok_or_else(|| ListenerFileError::BadField { field, detail: format!("{} is not an integer", excerpt(&number.to_string(), DETAIL_CHARS)) }),
        Some(other) => Err(ListenerFileError::BadField { field, detail: format!("expected an integer, found {}", JsonKind::of(other)) }),
    }
}

#[derive(Clone, PartialEq, Eq, Hash, Debug)]
pub enum ListenerFileError {
    NotJson { detail: String },
    NotAnObject { found: JsonKind },
    UnsupportedFormat { found: String },
    MissingField { field: &'static str },
    BadField { field: &'static str, detail: String },
}

impl ListenerFileError {
    pub fn is_garbage(&self) -> bool {
        !matches!(self, ListenerFileError::UnsupportedFormat { .. })
    }
}

impl fmt::Display for ListenerFileError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            ListenerFileError::NotJson { detail } => write!(f, "not JSON: {detail}"),
            ListenerFileError::NotAnObject { found } => write!(f, "expected a JSON object, found {found}"),
            ListenerFileError::UnsupportedFormat { found } => write!(f, "format version {found} is newer than this router understands"),
            ListenerFileError::MissingField { field } => write!(f, "missing \"{field}\""),
            ListenerFileError::BadField { field, detail } => write!(f, "bad \"{field}\": {detail}"),
        }
    }
}

impl std::error::Error for ListenerFileError {}

#[cfg(test)]
mod tests {
    use super::{ListenerFileError, ListenerFileKind, ListenerFileName, ListenerNotice};

    #[test]
    fn the_plugin_announcement_and_its_file_names_round_trip() {
        let notice = ListenerNotice::parse(br#"{"v":1,"pid":41896,"port":10500,"version":"9"}"#).unwrap();
        assert_eq!(notice.version.as_str(), "9");
        let departure = ListenerFileKind::Departure.file_name(notice.listener);
        assert_eq!(departure, "41896-10500.gone");
        assert_eq!(ListenerFileName::parse(&departure), Some(ListenerFileName { kind: ListenerFileKind::Departure, listener: Some(notice.listener) }));
    }

    #[test]
    fn newer_formats_are_kept_and_broken_files_are_garbage() {
        let newer = ListenerNotice::parse(br#"{"v":2,"pid":1,"port":2,"version":"9"}"#).unwrap_err();
        assert!(!newer.is_garbage());
        for broken in [&b"{"[..], b"[]", br#"{"pid":1,"port":2}"#, br#"{"pid":0,"port":2,"version":"9"}"#, br#"{"pid":1,"port":70000,"version":"9"}"#] {
            assert!(ListenerNotice::parse(broken).unwrap_err().is_garbage());
        }
        assert!(matches!(ListenerNotice::parse(br#"{"pid":1,"port":2,"version":null}"#), Err(ListenerFileError::MissingField { field: "version" })));
    }

    #[test]
    fn file_names_carry_kind_and_listener() {
        let name = ListenerFileName::parse("41896-10500.json").unwrap();
        assert_eq!(name.kind, ListenerFileKind::Announcement);
        assert_eq!(name.listener.map(|listener| (listener.pid.get(), listener.port.get())), Some((41_896, 10_500)));
        assert_eq!(ListenerFileName::parse("garbage.gone").map(|name| name.listener), Some(None));
        assert_eq!(ListenerFileName::parse("41896-10500.json.tmp"), None);
        assert_eq!(ListenerFileName::parse("no-extension"), None);
    }
}
