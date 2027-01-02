use serde_json::{Map, Value};

use crate::domain::arguments::{SLOT, VERSION};
use crate::domain::tool::RouterTool;

// build.rs serializes the snapshot with the slot argument added, each tool led by a comma, so a listing needs no JSON work at run time.
const PLUGIN_TOOLS: &str = include_str!(concat!(env!("OUT_DIR"), "/plugin_tools.json"));
const LATER_PAGE: &str = r#"{"tools":[]}"#;

#[derive(Clone, Debug)]
pub struct Catalog {
    first_page: String,
}

struct RouterToolSpec {
    title: &'static str,
    description: &'static str,
    string_arguments: &'static [(&'static str, &'static str)],
    required: &'static [&'static str],
    read_only: bool,
    destructive: bool,
}

impl Catalog {
    pub fn load() -> Catalog {
        let router_tools: Vec<String> = RouterTool::ALL.into_iter().map(|tool| router_tool(tool).to_string()).collect();
        Catalog { first_page: format!(r#"{{"tools":[{}{PLUGIN_TOOLS}]}}"#, router_tools.join(",")) }
    }

    pub fn list_result(&self, cursor: Option<&Value>) -> &str {
        match cursor {
            None => &self.first_page,
            Some(_) => LATER_PAGE,
        }
    }
}

fn spec(tool: RouterTool) -> RouterToolSpec {
    match tool {
        RouterTool::ListSlots => RouterToolSpec {
            title: "List Rhino Slots",
            description: "List all currently-running Rhino slots managed by this router. Slots whose Rhino has crashed are pruned before returning. User-started Rhinos that have advertised themselves since the last call are adopted into the list. The list lives in `payload` (an array of slot objects).",
            string_arguments: &[],
            required: &[],
            read_only: true,
            destructive: false,
        },
        RouterTool::SpawnSlot => RouterToolSpec {
            title: "Spawn Rhino Slot",
            description: "Launch a new Rhino instance and return its slot ID. Pass that ID as the `slot` arg on subsequent tool calls to target this Rhino.",
            string_arguments: &[(
                VERSION,
                "Rhino version: '8', '9', 'BETA', or 'WIP' ('9'/'BETA'/'WIP' are interchangeable). Omit to use the router's configured default.",
            )],
            required: &[],
            read_only: false,
            destructive: false,
        },
        RouterTool::CloseSlot => RouterToolSpec {
            title: "Close Rhino Slot",
            description: "Close a Rhino slot gracefully; adopted slots and other sessions' slots cannot be closed. Saves nothing. On success `payload.closed` is true. On failure `error.code` is one of: `slot_not_found` (no slot with that ID is currently running), `cannot_close_adopted` (the slot was a user-started Rhino, the router will not kill it; ask the user to close the Rhino window), `close_failed` (the router tried to close the slot but the operation did not complete; the slot may still be running).",
            string_arguments: &[(SLOT, "Slot ID returned by spawn_slot, or an animal-name slot adopted from a user-started Rhino")],
            required: &[SLOT],
            read_only: false,
            destructive: true,
        },
    }
}

fn router_tool(tool: RouterTool) -> Value {
    let spec = spec(tool);
    let properties = spec.string_arguments.iter().map(|(name, description)| ((*name).to_owned(), string_argument(description))).collect();
    let mut schema = Map::new();
    schema.insert("type".to_owned(), Value::from("object"));
    schema.insert("properties".to_owned(), Value::Object(properties));
    if !spec.required.is_empty() {
        schema.insert("required".to_owned(), Value::from(spec.required));
    }
    let annotations =
        object([("title", Value::from(spec.title)), ("readOnlyHint", Value::Bool(spec.read_only)), ("destructiveHint", Value::Bool(spec.destructive))]);
    object([
        ("name", Value::from(tool.name())),
        ("title", Value::from(spec.title)),
        ("description", Value::from(spec.description)),
        ("inputSchema", Value::Object(schema)),
        ("annotations", annotations),
    ])
}

fn string_argument(description: &str) -> Value {
    object([("type", Value::from("string")), ("description", Value::from(description))])
}

fn object<const N: usize>(members: [(&str, Value); N]) -> Value {
    Value::Object(members.into_iter().map(|(name, value)| (name.to_owned(), value)).collect())
}
