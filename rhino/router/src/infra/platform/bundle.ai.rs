use std::fs;
use std::path::{Path, PathBuf};

use super::super::locator::{Channel, Install};

const APPLICATIONS: &str = "/Applications";
const RHINO_BUNDLE_PREFIX: &str = "com.mcneel.rhinoceros";
pub(super) const IDENTIFIER_KEY: &str = "CFBundleIdentifier";
pub(super) const EXECUTABLE_KEY: &str = "CFBundleExecutable";
const VERSION_KEY: &str = "CFBundleShortVersionString";

pub(in crate::infra::platform) fn installs() -> Vec<Install> {
    let Ok(entries) = fs::read_dir(APPLICATIONS) else {
        return Vec::new();
    };
    entries.flatten().filter_map(|entry| install(entry.path())).collect()
}

fn install(path: PathBuf) -> Option<Install> {
    let name = path.file_name()?.to_str()?.to_ascii_lowercase();
    if !name.starts_with("rhino") || !name.ends_with(".app") {
        return None;
    }
    let plist = info_plist(&path)?;
    if !plist_string(&plist, IDENTIFIER_KEY)?.starts_with(RHINO_BUNDLE_PREFIX) {
        return None;
    }
    let major = plist_string(&plist, VERSION_KEY)?.split('.').next()?.trim().parse().ok()?;
    let modified = fs::metadata(&path).and_then(|metadata| metadata.modified()).ok();
    Some(Install { major, channel: Channel::from_name(&name), path, modified })
}

pub(super) fn info_plist(bundle: &Path) -> Option<String> {
    fs::read_to_string(bundle.join("Contents").join("Info.plist")).ok()
}

pub(super) fn plist_string<'a>(plist: &'a str, key: &str) -> Option<&'a str> {
    let (_, after_key) = plist.split_once(&format!("<key>{key}</key>"))?;
    let (value, _) = after_key.trim_start().strip_prefix("<string>")?.split_once("</string>")?;
    Some(value.trim())
}

pub(super) fn enclosing_app(executable: &Path) -> Option<&Path> {
    let macos = executable.parent()?;
    let contents = macos.parent()?;
    (macos.file_name()? == "MacOS" && contents.file_name()? == "Contents").then_some(contents.parent()?)
}
