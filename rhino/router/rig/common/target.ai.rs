use std::fs;
use std::path::{Path, PathBuf};
use std::time::UNIX_EPOCH;

use super::error::{Context, RigError, RigResult};
use super::files::unique_suffix;
use super::home::rig_root;

#[derive(Clone, PartialEq, Eq, Debug)]
pub struct LaunchTargets {
    eight: PathBuf,
    nine: PathBuf,
}

impl LaunchTargets {
    pub fn overrides(&self) -> [(&'static str, &Path); 4] {
        [("8", &self.eight), ("9", &self.nine), ("WIP", &self.nine), ("BETA", &self.nine)]
    }
}

pub fn launch_targets(fake_exe: &Path) -> RigResult<LaunchTargets> {
    let exe = fake_exe.canonicalize().context(format!("fake Rhino {}", fake_exe.display()))?;
    let identity = fs::metadata(&exe).context(format!("fake Rhino {}", exe.display()))?;
    let modified = identity.modified().ok().and_then(|time| time.duration_since(UNIX_EPOCH).ok()).map_or(0, |since| since.as_nanos());
    let key = format!("{}|{}|{modified}", exe.display(), identity.len());
    let hash = key.bytes().fold(0xcbf2_9ce4_8422_2325_u64, |hash, byte| (hash ^ u64::from(byte)).wrapping_mul(0x0100_0000_01b3));
    Ok(LaunchTargets { eight: target(&exe, hash, "8")?, nine: target(&exe, hash, "9")? })
}

fn staging_next_to(path: &Path) -> RigResult<PathBuf> {
    let parent = path.parent().context(format!("{} has no parent", path.display()))?;
    fs::create_dir_all(parent).context(format!("create {}", parent.display()))?;
    Ok(parent.join(format!(".staging-{}", unique_suffix())))
}

fn publish(staging: &Path, target: &Path, ready: &Path) -> RigResult<()> {
    match fs::rename(staging, target) {
        Ok(()) => Ok(()),
        Err(_) if ready.exists() => {
            let _ = fs::remove_dir_all(staging);
            Ok(())
        }
        Err(error) => Err(RigError::new(format!("move {} into place: {error}", target.display()))),
    }
}

#[cfg(unix)]
fn launcher_script(exe: &Path, exports: &[(&str, &str)]) -> String {
    let quoted = exe.to_string_lossy().replace('\'', "'\\''");
    let mut script = String::from("#!/bin/sh\n");
    for (name, value) in exports {
        script.push_str(&format!("{name}='{value}'\nexport {name}\n"));
    }
    script.push_str(&format!("exec '{quoted}' \"$@\"\n"));
    script
}

#[cfg(unix)]
fn write_launcher(path: &Path, script: &str) -> RigResult<()> {
    use std::os::unix::fs::PermissionsExt;

    fs::write(path, script).context(format!("write {}", path.display()))?;
    fs::set_permissions(path, fs::Permissions::from_mode(0o755)).context(format!("make {} executable", path.display()))
}

#[cfg(target_os = "macos")]
fn target(exe: &Path, hash: u64, major: &str) -> RigResult<PathBuf> {
    let app = rig_root().join("bundles").join(format!("FakeRhino{major}-{hash:016x}.app"));
    let launcher = |bundle: &Path| bundle.join("Contents").join("MacOS").join("FakeRhino");
    if launcher(&app).exists() {
        return Ok(app);
    }
    let staging = staging_next_to(&app)?;
    let macos = staging.join("Contents").join("MacOS");
    fs::create_dir_all(&macos).context(format!("create {}", macos.display()))?;
    let plist = format!(
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n<plist version=\"1.0\">\n<dict>\n  <key>CFBundleExecutable</key>\n  <string>FakeRhino</string>\n  <key>CFBundleIdentifier</key>\n  <string>com.example.rig.fakerhino{major}.{hash:016x}</string>\n  <key>CFBundleName</key>\n  <string>FakeRhino</string>\n  <key>CFBundlePackageType</key>\n  <string>APPL</string>\n  <key>CFBundleShortVersionString</key>\n  <string>{major}.0</string>\n  <key>CFBundleVersion</key>\n  <string>{major}.0</string>\n  <key>LSBackgroundOnly</key>\n  <true/>\n</dict>\n</plist>\n"
    );
    fs::write(staging.join("Contents").join("Info.plist"), plist).context("write Info.plist")?;
    write_launcher(&launcher(&staging), &launcher_script(exe, &[(super::FAKE_VERSION_ENV, major)]))?;
    publish(&staging, &app, &launcher(&app))?;
    Ok(app)
}

#[cfg(target_os = "linux")]
fn target(exe: &Path, hash: u64, major: &str) -> RigResult<PathBuf> {
    let dir = rig_root().join("hosts").join(format!("{hash:016x}-{major}"));
    let host = dir.join("rhino-mcp-host");
    if host.exists() {
        return Ok(host);
    }
    let staging = staging_next_to(&dir)?;
    fs::create_dir_all(&staging).context(format!("create {}", staging.display()))?;
    write_launcher(&staging.join("rhino-mcp-host"), &launcher_script(exe, &[(super::FAKE_VERSION_ENV, major), (super::FAKE_START_ENV, "host")]))?;
    publish(&staging, &dir, &host)?;
    Ok(host)
}

#[cfg(windows)]
fn target(exe: &Path, hash: u64, major: &str) -> RigResult<PathBuf> {
    let dir = rig_root().join("windows").join(format!("{hash:016x}")).join(format!("Rhino {major}"));
    let copy = dir.join("System").join("FakeRhino.exe");
    if copy.exists() {
        return Ok(copy);
    }
    let staging = staging_next_to(&dir)?;
    let system = staging.join("System");
    fs::create_dir_all(&system).context(format!("create {}", system.display()))?;
    fs::copy(exe, system.join("FakeRhino.exe")).context(format!("copy {}", exe.display()))?;
    publish(&staging, &dir, &copy)?;
    Ok(copy)
}
