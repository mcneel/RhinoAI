use std::collections::BTreeSet;
use std::fmt::{self, Write as _};
use std::fs;
use std::path::{Path, PathBuf};

use serde_json::{Map, Value};

const SNAPSHOT: &str = "snapshot/plugin-tools.json";
const SLOT_DESCRIPTION: &str = "Slot ID returned by spawn_slot. Omit to use the Rhino you're already working in (the one you last used, or one you have open); a new Rhino is auto-spawned only if none is running.";
const PLUGIN_TOOLS: &str = "../plugin/Tools";
const ROUTER_TOOLS: [&str; 3] = ["list_slots", "spawn_slot", "close_slot"];
const CONTROL_PREFIX: &str = "_router_";
const SLOT_ARGUMENT: &str = "slot";
const TOOL_ATTRIBUTE: &str = "[McpServerTool(";
const PANEL_ONLY_ATTRIBUTE: &str = "[InPanelOnly";
const DECLARATION_STARTS: [&str; 6] = ["public ", "internal ", "private ", "protected ", "static ", "async "];

struct GuardError(String);

impl fmt::Debug for GuardError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.0)
    }
}

struct SourceTool {
    name: String,
    panel_only: bool,
}

struct Snapshot {
    names: Vec<String>,
    listing: String,
}

#[allow(clippy::print_stdout, reason = "cargo reads build script directives from stdout")]
fn main() -> Result<(), GuardError> {
    let manifest_dir = PathBuf::from(env_var("CARGO_MANIFEST_DIR")?);
    let out_dir = PathBuf::from(env_var("OUT_DIR")?);
    println!("cargo:rerun-if-changed=build.ai.rs");
    println!("cargo:rerun-if-changed={SNAPSHOT}");
    println!("cargo:rerun-if-changed={PLUGIN_TOOLS}");

    let snapshot = read_snapshot(&manifest_dir.join(SNAPSHOT))?;
    let source = source_names(&manifest_dir.join(PLUGIN_TOOLS))?;
    compare(&snapshot.names, &source)?;
    write_file(&out_dir.join("baked_tools.rs"), &baked_tools(&snapshot.names))?;
    write_file(&out_dir.join("plugin_tools.json"), &snapshot.listing)?;
    Ok(())
}

fn env_var(name: &str) -> Result<String, GuardError> {
    std::env::var(name).map_err(|error| GuardError(format!("{name} is not set for the build script: {error}")))
}

fn read_snapshot(path: &Path) -> Result<Snapshot, GuardError> {
    let shown = path.display();
    let text = fs::read_to_string(path).map_err(|error| GuardError(format!("cannot read {shown}: {error}")))?;
    let tools = match serde_json::from_str::<Value>(&text) {
        Ok(Value::Array(tools)) => tools,
        Ok(_) => return Err(GuardError(format!("{shown} must hold a JSON array of tools"))),
        Err(error) => return Err(GuardError(format!("{shown} is not valid JSON: {error}"))),
    };
    let mut names = Vec::with_capacity(tools.len());
    let mut listing = String::with_capacity(text.len());
    let mut seen = BTreeSet::new();
    for mut tool in tools {
        let name = tool
            .get("name")
            .and_then(Value::as_str)
            .ok_or_else(|| GuardError(format!("{shown}: every tool needs a string \"name\"")))?
            .to_owned();
        check_name(&name).map_err(|problem| GuardError(format!("{shown}: tool \"{name}\" {problem}")))?;
        let properties = tool
            .get_mut("inputSchema")
            .and_then(Value::as_object_mut)
            .ok_or_else(|| GuardError(format!("{shown}: tool \"{name}\" needs an object \"inputSchema\"")))?
            .entry("properties")
            .or_insert_with(|| Value::Object(Map::new()))
            .as_object_mut()
            .ok_or_else(|| GuardError(format!("{shown}: tool \"{name}\" needs an object \"inputSchema.properties\"")))?;
        if properties.contains_key(SLOT_ARGUMENT) {
            return Err(GuardError(format!(
                "{shown}: tool \"{name}\" declares a \"{SLOT_ARGUMENT}\" argument, which the router reserves for picking the Rhino"
            )));
        }
        properties.insert(SLOT_ARGUMENT.to_owned(), slot_argument());
        if !seen.insert(name.clone()) {
            return Err(GuardError(format!("{shown}: tool \"{name}\" is listed twice")));
        }
        let _ = write!(listing, ",{tool}");
        names.push(name);
    }
    Ok(Snapshot { names, listing })
}

fn slot_argument() -> Value {
    let mut argument = Map::new();
    argument.insert("type".to_owned(), Value::from("string"));
    argument.insert("description".to_owned(), Value::from(SLOT_DESCRIPTION));
    Value::Object(argument)
}

fn check_name(name: &str) -> Result<(), &'static str> {
    if name.starts_with(CONTROL_PREFIX) {
        return Err("is a plugin control tool; the snapshot leaves out every _router_* tool");
    }
    if ROUTER_TOOLS.contains(&name) {
        return Err("has the name of a router tool");
    }
    let starts_with_letter = name.chars().next().is_some_and(|first| first.is_ascii_lowercase());
    let allowed = name.chars().all(|c| c.is_ascii_lowercase() || c.is_ascii_digit() || c == '_');
    if starts_with_letter && allowed {
        Ok(())
    } else {
        Err("must match [a-z][a-z0-9_]*")
    }
}

fn source_names(dir: &Path) -> Result<BTreeSet<String>, GuardError> {
    if !dir.is_dir() {
        return Err(GuardError(format!(
            "{} not found. The router build checks snapshot/plugin-tools.json against the plugin source, so rhino/plugin must sit beside rhino/router.",
            dir.display()
        )));
    }
    let mut files = Vec::new();
    collect_cs_files(dir, &mut files)?;
    let mut names = BTreeSet::new();
    for file in files {
        let bytes = fs::read(&file).map_err(|error| GuardError(format!("cannot read {}: {error}", file.display())))?;
        let text = String::from_utf8_lossy(&bytes);
        names.extend(tools_in(&text).into_iter().filter(|tool| !tool.panel_only).map(|tool| tool.name));
    }
    Ok(names)
}

fn collect_cs_files(dir: &Path, files: &mut Vec<PathBuf>) -> Result<(), GuardError> {
    let entries = fs::read_dir(dir).map_err(|error| GuardError(format!("cannot list {}: {error}", dir.display())))?;
    for entry in entries {
        let entry = entry.map_err(|error| GuardError(format!("cannot list {}: {error}", dir.display())))?;
        let path = entry.path();
        if path.is_dir() {
            collect_cs_files(&path, files)?;
        } else if path.extension().is_some_and(|extension| extension == "cs") {
            files.push(path);
        }
    }
    Ok(())
}

fn tools_in(text: &str) -> Vec<SourceTool> {
    let lines: Vec<&str> = text.lines().map(str::trim_start).collect();
    let mut tools = Vec::new();
    for (index, line) in lines.iter().enumerate() {
        let Some(name) = line.strip_prefix(TOOL_ATTRIBUTE).and_then(quoted) else {
            continue;
        };
        let panel_only = lines
            .iter()
            .skip(index + 1)
            .take_while(|following| !DECLARATION_STARTS.iter().any(|start| following.starts_with(start)))
            .any(|following| following.starts_with(PANEL_ONLY_ATTRIBUTE));
        tools.push(SourceTool { name, panel_only });
    }
    tools
}

fn quoted(rest: &str) -> Option<String> {
    let rest = rest.trim_start().strip_prefix('"')?;
    let end = rest.find('"')?;
    rest.get(..end).map(str::to_owned)
}

fn compare(snapshot: &[String], source: &BTreeSet<String>) -> Result<(), GuardError> {
    let baked: BTreeSet<&str> = snapshot.iter().map(String::as_str).collect();
    let missing: Vec<&str> = source.iter().map(String::as_str).filter(|name| !baked.contains(name)).collect();
    let extra: Vec<&str> = baked.iter().copied().filter(|name| !source.contains(*name)).collect();
    if missing.is_empty() && extra.is_empty() {
        return Ok(());
    }
    Err(GuardError(format!(
        "snapshot/plugin-tools.json no longer matches the [McpServerTool] attributes under ../plugin/Tools.\n\
         \x20 In the plugin source but missing from the snapshot: {}\n\
         \x20 In the snapshot but gone from the plugin source: {}\n\
         Refresh the snapshot: start Rhino with this branch's plugin, POST {{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}} \
         to its listener at http://127.0.0.1:<port>/, drop every tool named _router_*, sort the rest by name and save the array \
         with two-space indentation as rhino/router/snapshot/plugin-tools.json. Tools marked [InPanelOnly] are not served there \
         and this check skips them too.",
        listed(&missing),
        listed(&extra)
    )))
}

fn listed(names: &[&str]) -> String {
    if names.is_empty() { "none".to_owned() } else { names.join(", ") }
}

fn baked_tools(names: &[String]) -> String {
    let mut out = format!("static BAKED: [PluginTool; {}] = [\n", names.len());
    for name in names {
        let _ = writeln!(out, "    PluginTool(\"{name}\"),");
    }
    out.push_str("];\n");
    out
}

fn write_file(path: &Path, contents: &str) -> Result<(), GuardError> {
    fs::write(path, contents).map_err(|error| GuardError(format!("cannot write {}: {error}", path.display())))
}
