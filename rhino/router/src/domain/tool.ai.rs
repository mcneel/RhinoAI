use std::fmt;

use super::version::RhinoVersion;

pub const SNAPSHOT_JSON: &str = include_str!("../../snapshot/plugin-tools.json");

#[derive(Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord)]
pub struct PluginTool(&'static str);

include!(concat!(env!("OUT_DIR"), "/baked_tools.rs"));

impl PluginTool {
    pub fn find(name: &str) -> Option<PluginTool> {
        BAKED.iter().copied().find(|tool| tool.0 == name)
    }

    pub fn name(self) -> &'static str {
        self.0
    }

    pub fn version_pin(self) -> Option<RhinoVersion> {
        self.0.starts_with("g2_").then_some(RhinoVersion::Wip)
    }
}

impl fmt::Debug for PluginTool {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.0)
    }
}

impl fmt::Display for PluginTool {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.0)
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub enum RouterTool {
    ListSlots,
    SpawnSlot,
    CloseSlot,
}

impl RouterTool {
    pub const ALL: [RouterTool; 3] = [RouterTool::ListSlots, RouterTool::SpawnSlot, RouterTool::CloseSlot];

    pub fn find(name: &str) -> Option<RouterTool> {
        RouterTool::ALL.into_iter().find(|tool| tool.name() == name)
    }

    pub fn name(self) -> &'static str {
        match self {
            RouterTool::ListSlots => "list_slots",
            RouterTool::SpawnSlot => "spawn_slot",
            RouterTool::CloseSlot => "close_slot",
        }
    }
}

impl fmt::Display for RouterTool {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.name())
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub enum Tool {
    Router(RouterTool),
    Plugin(PluginTool),
}

impl Tool {
    pub fn find(name: &str) -> Option<Tool> {
        RouterTool::find(name).map(Tool::Router).or_else(|| PluginTool::find(name).map(Tool::Plugin))
    }

    pub fn name(self) -> &'static str {
        match self {
            Tool::Router(tool) => tool.name(),
            Tool::Plugin(tool) => tool.name(),
        }
    }
}

impl fmt::Display for Tool {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.name())
    }
}

#[cfg(test)]
mod tests {
    use serde_json::Value;

    use super::{PluginTool, RouterTool, SNAPSHOT_JSON, Tool};
    use crate::domain::version::RhinoVersion;

    fn snapshot_names() -> Vec<String> {
        let tools: Vec<Value> = serde_json::from_str(SNAPSHOT_JSON).unwrap();
        tools.iter().map(|tool| tool["name"].as_str().unwrap().to_owned()).collect()
    }

    #[test]
    fn every_snapshot_tool_is_baked_and_names_are_case_sensitive() {
        for name in snapshot_names() {
            assert_eq!(Tool::find(&name).map(Tool::name), Some(name.as_str()));
        }
        assert_eq!(Tool::find("run_python").map(|tool| matches!(tool, Tool::Plugin(_))), Some(true));
        assert_eq!(Tool::find("list_slots"), Some(Tool::Router(RouterTool::ListSlots)));
        assert_eq!(Tool::find("LIST_SLOTS"), None);
        assert_eq!(Tool::find("ask_user"), None);
        assert_eq!(Tool::find("_router_quit_app"), None);
    }

    #[test]
    fn grasshopper_two_tools_and_only_they_are_pinned_to_the_nine_family() {
        for name in snapshot_names() {
            let pin = PluginTool::find(&name).and_then(PluginTool::version_pin);
            assert_eq!(pin.is_some(), name.starts_with("g2_"), "{name}");
            assert!(pin.is_none_or(|pin| pin.is_compatible(RhinoVersion::Nine)), "{name}");
        }
    }
}
