use std::fs::{self, File};
use std::io::{self, Read};
use std::path::{Path, PathBuf};
use std::time::SystemTime;

use crate::domain::ids::{Listener, Pid, Port};
use crate::domain::listener_file::{ListenerFileError, ListenerFileKind, ListenerFileName, ListenerNotice};

const MAX_FILE_BYTES: u64 = 64 * 1024;

#[derive(Debug)]
pub struct ListenerFile {
    pub path: PathBuf,
    pub name: ListenerFileName,
    pub modified: Option<SystemTime>,
    pub notice: Result<ListenerNotice, ListenerFileError>,
}

impl ListenerFile {
    pub fn kind(&self) -> ListenerFileKind {
        self.name.kind
    }

    pub fn listener(&self) -> Option<Listener> {
        match &self.notice {
            Ok(notice) => Some(notice.listener),
            Err(_) => self.name.listener,
        }
    }
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub struct ListenerDir {
    path: PathBuf,
}

impl ListenerDir {
    pub fn new(path: PathBuf) -> ListenerDir {
        ListenerDir { path }
    }

    pub fn path(&self) -> &Path {
        &self.path
    }

    pub fn scan(&self) -> io::Result<Vec<ListenerFile>> {
        let entries = match fs::read_dir(&self.path) {
            Ok(entries) => entries,
            Err(error) if error.kind() == io::ErrorKind::NotFound => return Ok(Vec::new()),
            Err(error) => return Err(error),
        };
        let mut files = Vec::new();
        for entry in entries.flatten() {
            let Some(name) = entry.file_name().to_str().and_then(ListenerFileName::parse) else {
                continue;
            };
            let Ok(metadata) = entry.metadata() else {
                continue;
            };
            if !metadata.is_file() {
                continue;
            }
            let path = entry.path();
            let Ok(notice) = read_notice(&path) else {
                continue;
            };
            files.push(ListenerFile { path, name, modified: metadata.modified().ok(), notice });
        }
        files.sort_by(|left, right| left.path.cmp(&right.path));
        Ok(files)
    }

    pub fn remove(&self, file: &ListenerFile) -> io::Result<()> {
        remove_path(&file.path)
    }

    pub fn remove_file_of(&self, listener: Listener, kind: ListenerFileKind) -> io::Result<()> {
        remove_path(&self.file_path(listener, kind))
    }

    pub fn newest_announcement_on(&self, port: Port) -> io::Result<Option<(Pid, SystemTime)>> {
        let entries = match fs::read_dir(&self.path) {
            Ok(entries) => entries,
            Err(error) if error.kind() == io::ErrorKind::NotFound => return Ok(None),
            Err(error) => return Err(error),
        };
        let mut newest: Option<(Pid, SystemTime)> = None;
        for entry in entries.flatten() {
            let Some(name) = entry.file_name().to_str().and_then(ListenerFileName::parse) else {
                continue;
            };
            let Some(listener) = name.listener.filter(|listener| name.kind == ListenerFileKind::Announcement && listener.port == port) else {
                continue;
            };
            let Ok(modified) = entry.metadata().and_then(|metadata| metadata.modified()) else {
                continue;
            };
            if newest.is_none_or(|(_, latest)| modified > latest) {
                newest = Some((listener.pid, modified));
            }
        }
        Ok(newest)
    }

    pub fn remove_announcement_older_than(&self, listener: Listener, observed: SystemTime) -> io::Result<()> {
        let path = self.file_path(listener, ListenerFileKind::Announcement);
        match fs::metadata(&path).and_then(|metadata| metadata.modified()) {
            Ok(modified) if modified > observed => Ok(()),
            Ok(_) => remove_path(&path),
            Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(()),
            Err(error) => Err(error),
        }
    }

    pub fn departed(&self, listener: Listener) -> bool {
        let Ok(departure) = fs::metadata(self.file_path(listener, ListenerFileKind::Departure)) else {
            return false;
        };
        let Ok(announcement) = fs::metadata(self.file_path(listener, ListenerFileKind::Announcement)) else {
            return true;
        };
        match (departure.modified(), announcement.modified()) {
            (Ok(departed), Ok(announced)) => announced <= departed,
            _ => true,
        }
    }

    fn file_path(&self, listener: Listener, kind: ListenerFileKind) -> PathBuf {
        self.path.join(kind.file_name(listener))
    }
}

fn remove_path(path: &Path) -> io::Result<()> {
    match fs::remove_file(path) {
        Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(()),
        other => other,
    }
}

fn read_notice(path: &Path) -> io::Result<Result<ListenerNotice, ListenerFileError>> {
    let mut bytes = Vec::new();
    File::open(path)?.take(MAX_FILE_BYTES.saturating_add(1)).read_to_end(&mut bytes)?;
    if u64::try_from(bytes.len()).is_ok_and(|length| length > MAX_FILE_BYTES) {
        return Ok(Err(ListenerFileError::NotJson { detail: format!("the file is larger than {MAX_FILE_BYTES} bytes") }));
    }
    Ok(ListenerNotice::parse(&bytes))
}
