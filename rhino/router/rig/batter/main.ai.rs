#[path = "checks.ai.rs"]
mod checks;
#[path = "../common/mod.ai.rs"]
mod common;
#[path = "rng.ai.rs"]
mod rng;
#[path = "world.ai.rs"]
mod world;

use std::collections::{BTreeMap, BTreeSet};
use std::io::{self, Write};
use std::path::PathBuf;
use std::process::ExitCode;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use common::{RigError, RigResult};
use world::{Settings, World};

const USAGE: &str = "usage: batter --seconds N [--seed N] [--routers N] [--router PATH] [--fake PATH] [--without ACTION,...]";
const ROUTER_BIN_ENV: &str = "ROUTER_BIN";

fn sibling(name: &str) -> RigResult<PathBuf> {
    let exe = std::env::current_exe()?;
    let dir = exe.parent().ok_or_else(|| RigError::new("the batter binary has no directory"))?;
    Ok(dir.join(format!("{name}{}", std::env::consts::EXE_SUFFIX)))
}

fn number<T: std::str::FromStr>(flag: &str, value: Option<String>) -> RigResult<T> {
    let value = value.ok_or_else(|| RigError::new(format!("{flag} needs a value")))?;
    value.parse().map_err(|_| RigError::new(format!("{flag} {value} is not a number")))
}

fn parse(mut args: impl Iterator<Item = String>) -> RigResult<Settings> {
    let mut seconds = None;
    let mut seed = None;
    let mut routers = 3_usize;
    let mut router_exe = std::env::var_os(ROUTER_BIN_ENV).filter(|path| !path.is_empty()).map(PathBuf::from);
    let mut fake_exe = None;
    let mut without = BTreeSet::new();
    while let Some(flag) = args.next() {
        match flag.as_str() {
            "--seconds" => seconds = Some(number::<u64>(&flag, args.next())?),
            "--seed" => seed = Some(number::<u64>(&flag, args.next())?),
            "--routers" => routers = number(&flag, args.next())?,
            "--router" => router_exe = args.next().map(PathBuf::from),
            "--fake" => fake_exe = args.next().map(PathBuf::from),
            "--without" => {
                let known = world::action_labels();
                for label in args.next().unwrap_or_default().split(',').filter(|label| !label.is_empty()) {
                    if !known.contains(&label) {
                        return Err(RigError::new(format!("unknown action {label}; actions are {}", known.join(","))));
                    }
                    without.insert(label.to_owned());
                }
            }
            other => return Err(RigError::new(format!("unknown argument {other}"))),
        }
    }
    let seconds = seconds.filter(|seconds| *seconds > 0).ok_or_else(|| RigError::new("--seconds is required and must be positive"))?;
    if !(1..=6).contains(&routers) {
        return Err(RigError::new("--routers must be between 1 and 6"));
    }
    let seed = seed.unwrap_or_else(|| SystemTime::now().duration_since(UNIX_EPOCH).map_or(1, |since| since.as_secs() ^ u64::from(since.subsec_nanos())));
    let router_exe = match router_exe {
        Some(path) => path,
        None => sibling("rhino-mcp-router")?,
    };
    let fake_exe = match fake_exe {
        Some(path) => path,
        None => sibling("fake-rhino")?,
    };
    Ok(Settings { seconds, seed, routers, router_exe, fake_exe, without })
}

fn say(line: &str) {
    let _ = writeln!(io::stdout(), "{line}");
}

fn run(settings: &Settings) -> RigResult<usize> {
    let without = settings.without.iter().map(String::as_str).collect::<Vec<_>>().join(",");
    let replay_without = if without.is_empty() { String::new() } else { format!(" --without {without}") };
    say(&format!(
        "batter: seed {} for {} s with {} routers ({}); replay with --seed {} --seconds {} --routers {}{replay_without}",
        settings.seed,
        settings.seconds,
        settings.routers,
        settings.router_exe.display(),
        settings.seed,
        settings.seconds,
        settings.routers
    ));
    let mut world = World::new(settings)?;
    say(&format!("batter: home {}", world.rig.home().root().display()));
    let end = Instant::now() + Duration::from_secs(settings.seconds);
    while Instant::now() < end {
        world.step();
        world.poll();
        if world.due_audit() {
            world.audit();
        }
        if world.due_bounds() {
            world.bounds();
        }
        world.pause();
    }
    world.poll();
    world.audit();
    world.finish();
    world.audit();
    summarize(&world);
    Ok(world.violations.len())
}

fn summarize(world: &World) {
    let actions: Vec<String> = world.counts.iter().map(|(action, count)| format!("{action}={count}")).collect();
    say(&format!("batter: actions {}", actions.join(" ")));
    say(&format!("batter: {} responses checked, {} Rhinos started", world.checked, world.rig.fakes().map(|fakes| fakes.len()).unwrap_or_default()));
    let mut by_invariant: BTreeMap<&str, Vec<&str>> = BTreeMap::new();
    for violation in &world.violations {
        by_invariant.entry(violation.invariant).or_default().push(&violation.detail);
    }
    if by_invariant.is_empty() {
        say("batter: no invariant violated");
        return;
    }
    for (invariant, details) in &by_invariant {
        say(&format!("batter: {invariant} violated {} times", details.len()));
        for detail in details.iter().take(5) {
            say(&format!("  {detail}"));
        }
    }
    say(&format!("batter: kept {} for inspection (batter-actions.log, router-*.stderr, fakes/)", world.rig.home().root().display()));
}

fn main() -> ExitCode {
    let settings = match parse(std::env::args().skip(1)) {
        Ok(settings) => settings,
        Err(error) => {
            let _ = writeln!(io::stderr(), "batter: {error}\n{USAGE}");
            return ExitCode::from(2);
        }
    };
    match run(&settings) {
        Ok(0) => ExitCode::SUCCESS,
        Ok(_) => ExitCode::from(1),
        Err(error) => {
            let _ = writeln!(io::stderr(), "batter: {error}");
            ExitCode::from(2)
        }
    }
}
