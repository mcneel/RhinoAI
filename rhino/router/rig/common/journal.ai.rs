use std::fs::{self, File, OpenOptions};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::{Mutex, PoisonError};
use std::time::{SystemTime, UNIX_EPOCH};

use serde::{Deserialize, Serialize};
use serde_json::Value;

use super::error::{Context, RigResult};

pub fn dir(home_root: &Path) -> PathBuf {
    home_root.join("fakes")
}

#[derive(Clone, Copy, PartialEq, Eq, Debug, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Start {
    User,
    RunScript,
    Host,
}

#[derive(Clone, Copy, PartialEq, Eq, Debug, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ExitReason {
    Quit,
    Crash,
    StdinClosed,
    ExitEarly,
    BindFailed,
}

#[derive(Clone, PartialEq, Debug, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Event {
    Started { start: Start, autostart: Option<u16>, mode: String, version: String, tag: Option<String> },
    Listening { port: u16, announced: bool },
    BindFailed { port: u16 },
    Call { port: u16, tool: String, arguments: Value },
    Stopped { port: u16, departure: bool },
    Exiting { reason: ExitReason },
}

#[derive(Clone, PartialEq, Debug, Serialize, Deserialize)]
pub struct Entry {
    pub at_ms: u128,
    pub event: Event,
}

#[derive(Debug)]
pub struct Journal {
    file: Mutex<File>,
}

impl Journal {
    pub fn create(home_root: &Path, pid: u32) -> RigResult<Journal> {
        let dir = dir(home_root);
        fs::create_dir_all(&dir).context(format!("create {}", dir.display()))?;
        let path = dir.join(format!("{pid}.jsonl"));
        let file = OpenOptions::new().create(true).append(true).open(&path).context(format!("open {}", path.display()))?;
        Ok(Journal { file: Mutex::new(file) })
    }

    pub fn record(&self, event: Event) -> RigResult<()> {
        let at_ms = SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |since| since.as_millis());
        let mut line = serde_json::to_vec(&Entry { at_ms, event })?;
        line.push(b'\n');
        self.file.lock().unwrap_or_else(PoisonError::into_inner).write_all(&line)?;
        Ok(())
    }
}

#[derive(Clone, Debug)]
pub struct FakeLog {
    pub pid: u32,
    pub entries: Vec<Entry>,
}

#[derive(Clone, Copy, Debug)]
pub struct CallRecord<'a> {
    pub port: u16,
    pub tool: &'a str,
    pub arguments: &'a Value,
}

impl FakeLog {
    fn events(&self) -> impl Iterator<Item = &Event> {
        self.entries.iter().map(|entry| &entry.event)
    }

    pub fn start(&self) -> Option<Start> {
        self.events().find_map(|event| match event {
            Event::Started { start, .. } => Some(*start),
            _ => None,
        })
    }

    pub fn tag(&self) -> Option<&str> {
        self.events().find_map(|event| match event {
            Event::Started { tag, .. } => tag.as_deref(),
            _ => None,
        })
    }

    pub fn launched_by_router(&self) -> bool {
        matches!(self.start(), Some(Start::RunScript | Start::Host))
    }

    pub fn listening(&self) -> Vec<u16> {
        let mut ports = Vec::new();
        for event in self.events() {
            match event {
                Event::Listening { port, .. } => ports.push(*port),
                Event::Stopped { port, .. } => ports.retain(|open| open != port),
                _ => {}
            }
        }
        ports
    }

    pub fn ever_listened(&self, port: u16) -> bool {
        self.events().any(|event| matches!(event, Event::Listening { port: open, .. } if *open == port))
    }

    pub fn stopped_ports(&self) -> Vec<(u16, bool)> {
        self.events()
            .filter_map(|event| match event {
                Event::Stopped { port, departure } => Some((*port, *departure)),
                _ => None,
            })
            .collect()
    }

    pub fn calls(&self) -> Vec<CallRecord<'_>> {
        self.events()
            .filter_map(|event| match event {
                Event::Call { port, tool, arguments } => Some(CallRecord { port: *port, tool, arguments }),
                _ => None,
            })
            .collect()
    }

    pub fn exit_reason(&self) -> Option<ExitReason> {
        self.events().find_map(|event| match event {
            Event::Exiting { reason } => Some(*reason),
            _ => None,
        })
    }
}

pub fn read_all(dir: &Path) -> RigResult<Vec<FakeLog>> {
    let mut logs = Vec::new();
    let listing = match fs::read_dir(dir) {
        Ok(listing) => listing,
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => return Ok(logs),
        Err(error) => return Err(error).context(format!("list {}", dir.display())),
    };
    for item in listing {
        let path = item?.path();
        let Some(pid) = path.file_name().and_then(|name| name.to_str()).and_then(|name| name.strip_suffix(".jsonl")).and_then(|pid| pid.parse().ok()) else {
            continue;
        };
        logs.push(read_log(&path, pid)?);
    }
    logs.sort_by_key(|log| log.entries.first().map(|entry| entry.at_ms));
    Ok(logs)
}

pub fn read(dir: &Path, pid: u32) -> RigResult<Option<FakeLog>> {
    let path = dir.join(format!("{pid}.jsonl"));
    if !path.exists() {
        return Ok(None);
    }
    read_log(&path, pid).map(Some)
}

fn read_log(path: &Path, pid: u32) -> RigResult<FakeLog> {
    let bytes = fs::read(path).context(format!("read {}", path.display()))?;
    let complete = bytes.iter().rposition(|byte| *byte == b'\n').and_then(|end| bytes.get(..end)).unwrap_or_default();
    let entries = complete
        .split(|byte| *byte == b'\n')
        .filter(|line| !line.is_empty())
        .map(|line| serde_json::from_slice::<Entry>(line).context(format!("journal {}", path.display())))
        .collect::<RigResult<Vec<Entry>>>()?;
    Ok(FakeLog { pid, entries })
}
