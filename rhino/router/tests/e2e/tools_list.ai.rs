use std::collections::BTreeSet;

use rhino_mcp_router::domain::tool::SNAPSHOT_JSON;
use serde_json::{Value, json};

use crate::{EXIT_BUDGET, rig};

fn without_slot(schema: &Value, plugin_schema: &Value) -> Value {
    let mut schema = schema.clone();
    if let Some(properties) = schema.get_mut("properties").and_then(Value::as_object_mut) {
        properties.remove("slot");
        if properties.is_empty() && plugin_schema.get("properties").is_none() {
            schema.as_object_mut().map(|object| object.remove("properties"));
        }
    }
    schema
}

#[test]
fn tools_list_serves_the_baked_plugin_tools_plus_router_tools() {
    let rig = rig("tools-list").unwrap();
    let mut router = rig.router(&[], &[]).unwrap();
    let listed = router.result("tools/list", json!({})).unwrap();
    let served = listed["tools"].as_array().unwrap();
    let snapshot: Vec<Value> = serde_json::from_str(SNAPSHOT_JSON).unwrap();

    let names: BTreeSet<&str> = served.iter().filter_map(|tool| tool["name"].as_str()).collect();
    let mut expected: BTreeSet<&str> = snapshot.iter().filter_map(|tool| tool["name"].as_str()).collect();
    expected.extend(["list_slots", "spawn_slot", "close_slot"]);
    assert_eq!(names, expected);
    assert_eq!(served.len(), expected.len(), "every tool is listed once");

    for plugin_tool in &snapshot {
        let name = plugin_tool["name"].as_str().unwrap();
        let tool = served.iter().find(|tool| tool["name"] == name).unwrap();
        for field in ["title", "description", "annotations"] {
            assert_eq!(tool[field], plugin_tool[field], "{name}: {field}");
        }
        let schema = &tool["inputSchema"];
        assert_eq!(schema["properties"]["slot"]["type"], "string", "{name}: slot");
        let required = schema["required"].as_array().cloned().unwrap_or_default();
        assert!(!required.contains(&json!("slot")), "{name}: slot is never required");
        assert_eq!(without_slot(schema, &plugin_tool["inputSchema"]), plugin_tool["inputSchema"], "{name}: inputSchema");
    }

    let next_page = router.result("tools/list", json!({"cursor": "next"})).unwrap();
    assert_eq!(next_page["tools"], json!([]));
    assert!(router.finish(EXIT_BUDGET).unwrap().status.success());
}
