use std::fs::{self, File, OpenOptions};
use std::io::{self, BufRead as _, BufReader, Read, Write as _};
use std::path::{Path, PathBuf};
use std::process::Child;
use std::sync::mpsc::{self, Receiver, Sender};
use std::sync::{Arc, Mutex, PoisonError};
use std::thread;
use std::time::{Duration, SystemTime};

use crate::domain::facts::HostLog;
use crate::domain::ids::{Pid, SlotId};

const PREFIX: &str = "rhino-mcp-host-";
const SUFFIX: &str = ".log";
const RETENTION: Duration = Duration::from_secs(7 * 24 * 60 * 60);
const MAX_LINE_BYTES: u64 = 64 * 1024;

type SharedFile = Arc<Mutex<File>>;
type LastLine = Arc<Mutex<Option<String>>>;

#[derive(Debug)]
pub(super) struct HostOutput {
    path: Option<PathBuf>,
    last_stderr_line: LastLine,
    drained: Option<Receiver<()>>,
}

pub(super) fn capture(child: &mut Child, logs_dir: &Path, slot: &SlotId, pid: Pid) -> io::Result<HostOutput> {
    let log = open_log(logs_dir, slot, pid).map(|(path, file)| (path, Arc::new(Mutex::new(file))));
    let file = log.as_ref().map(|(_, file)| Arc::clone(file));
    let last_stderr_line = LastLine::default();
    let (sender, drained) = mpsc::channel();
    if let Some(stdout) = child.stdout.take() {
        copy_in_background(stdout, "out", file.clone(), None, sender.clone())?;
    }
    if let Some(stderr) = child.stderr.take() {
        copy_in_background(stderr, "err", file, Some(Arc::clone(&last_stderr_line)), sender)?;
    }
    Ok(HostOutput { path: log.map(|(path, _)| path), last_stderr_line, drained: Some(drained) })
}

impl HostOutput {
    pub(super) fn host_log(&self) -> Option<HostLog> {
        let path = self.path.clone()?;
        let last_stderr_line = self.last_stderr_line.lock().unwrap_or_else(PoisonError::into_inner).clone();
        Some(HostLog { path, last_stderr_line })
    }

    pub(super) fn wait_drained(&mut self, timeout: Duration) {
        if let Some(drained) = self.drained.take() {
            let _ = drained.recv_timeout(timeout);
        }
    }
}

fn open_log(logs_dir: &Path, slot: &SlotId, pid: Pid) -> Option<(PathBuf, File)> {
    fs::create_dir_all(logs_dir).ok()?;
    sweep(logs_dir);
    let path = logs_dir.join(format!("{PREFIX}{}-{pid}{SUFFIX}", slot.as_str().replace('/', "_")));
    let file = OpenOptions::new().create(true).append(true).open(&path).ok()?;
    Some((path, file))
}

fn copy_in_background(
    stream: impl Read + Send + 'static,
    tag: &'static str,
    file: Option<SharedFile>,
    last: Option<LastLine>,
    drained: Sender<()>,
) -> io::Result<()> {
    thread::Builder::new().name(format!("host-{tag}")).spawn(move || {
        copy_lines(stream, tag, file.as_ref(), last.as_ref());
        drop(drained);
    })?;
    Ok(())
}

fn copy_lines(stream: impl Read, tag: &str, file: Option<&SharedFile>, last: Option<&LastLine>) {
    let mut reader = BufReader::new(stream);
    let mut line = Vec::new();
    loop {
        line.clear();
        match reader.by_ref().take(MAX_LINE_BYTES).read_until(b'\n', &mut line) {
            Ok(0) | Err(_) => return,
            Ok(_) => {}
        }
        let text = String::from_utf8_lossy(&line);
        let text = text.trim_end_matches(['\n', '\r']);
        if let Some(file) = file {
            let stamped = format!("{} {tag} {text}\n", super::clock());
            let _ = file.lock().unwrap_or_else(PoisonError::into_inner).write_all(stamped.as_bytes());
        }
        if let Some(last) = last
            && !text.trim().is_empty()
        {
            *last.lock().unwrap_or_else(PoisonError::into_inner) = Some(text.to_owned());
        }
    }
}

fn sweep(logs_dir: &Path) {
    let (Ok(entries), Some(cutoff)) = (fs::read_dir(logs_dir), SystemTime::now().checked_sub(RETENTION)) else {
        return;
    };
    for entry in entries.flatten() {
        let is_host_log = entry.file_name().to_str().is_some_and(|name| name.starts_with(PREFIX) && name.ends_with(SUFFIX));
        let expired = entry.metadata().and_then(|metadata| metadata.modified()).is_ok_and(|modified| modified < cutoff);
        if is_host_log && expired {
            let _ = fs::remove_file(entry.path());
        }
    }
}
