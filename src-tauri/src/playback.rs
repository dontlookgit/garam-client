//! Playback action files (`<demo>.dem.json`) read by the CS2 plugin.
//!
//! The format is CS Demo Manager's: an array of sequences, each a list of
//! `{tick, cmd}` actions the plugin runs when the demo reaches that tick. The
//! highlight logic mirrors CS Demo Manager's player highlights/lowlights.

use std::path::{Path, PathBuf};

use anyhow::{bail, Result};
use serde::{Deserialize, Serialize};
use serde_json::Value;

/// Commands earlier than ~1.5 s may be skipped after `demo_gototick 0`.
const MIN_TICK: i64 = 96;
/// Actions further apart than this are joined by a skip instead of playing
/// through the gap.
const MAX_SECONDS_BETWEEN_ACTIONS: i64 = 15;

#[derive(Serialize)]
struct Action {
    tick: i64,
    cmd: String,
}

#[derive(Serialize, Default)]
struct Sequence {
    actions: Vec<Action>,
}

pub struct ActionsFile {
    actions: Vec<Action>,
}

impl ActionsFile {
    pub fn new() -> Self {
        Self {
            actions: Vec::new(),
        }
    }

    fn push(&mut self, tick: i64, cmd: impl Into<String>) {
        self.actions.push(Action {
            tick: tick.max(MIN_TICK),
            cmd: cmd.into(),
        });
    }

    pub fn go_to_tick(&mut self, at: i64, to: i64) {
        self.push(at, format!("demo_gototick {}", to.max(0)));
    }

    /// `spec_player` takes the controller entity index (`slot + 1`);
    /// `spec_mode 1` (first person) must come first or it may be ignored.
    pub fn spec_player(&mut self, tick: i64, slot: u8) {
        self.push(tick, "spec_mode 1");
        self.push(tick, format!("spec_player {}", slot as u32 + 1));
    }

    /// `tv_listen_voice_indices[_h]` are a 64-bit mask of player slots.
    pub fn voices(&mut self, tick: i64, mask: u64) {
        self.push(tick, format!("tv_listen_voice_indices {}", (mask as u32) as i32));
        self.push(tick, format!("tv_listen_voice_indices_h {}", ((mask >> 32) as u32) as i32));
    }

    pub fn buttons_overlay(&mut self, tick: i64, on: bool) {
        self.push(tick, format!("csdm_buttons_overlay {}", u8::from(on)));
    }

    pub fn stop(&mut self, tick: i64) {
        self.push(tick, "disconnect");
    }

    pub fn write(self, demo: &Path) -> Result<PathBuf> {
        let path = actions_path(demo);
        let sequences = vec![Sequence {
            actions: self.actions,
        }];
        std::fs::write(&path, serde_json::to_vec_pretty(&sequences)?)?;
        Ok(path)
    }
}

pub fn actions_path(demo: &Path) -> PathBuf {
    let mut name = demo.as_os_str().to_owned();
    name.push(".json");
    PathBuf::from(name)
}

// ---- Requests from the UI ---------------------------------------------------

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase", tag = "kind")]
pub enum WatchMode {
    /// Play from the start.
    Demo,
    /// Jump to a tick, optionally following a player.
    Tick { tick: i64, player: Option<u8> },
    /// The player's kills (`highlights`) or deaths (`lowlights`), seen from
    /// their own camera (`player`) or their opponent's (`enemy`).
    Highlights {
        player: u8,
        deaths: bool,
        perspective: String,
        /// Restrict to these rounds; all rounds when empty.
        #[serde(default)]
        rounds: Vec<u16>,
    },
}

#[derive(Debug, Clone, Copy)]
pub struct Options {
    pub tick_rate: i64,
    pub before_seconds: i64,
    pub after_seconds: i64,
    /// `all`, `player` or `off`.
    pub voices: VoiceMode,
    pub buttons_overlay: bool,
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub enum VoiceMode {
    All,
    Player,
    Off,
}

impl VoiceMode {
    pub fn parse(value: &str) -> Self {
        match value {
            "player" => Self::Player,
            "off" => Self::Off,
            _ => Self::All,
        }
    }
}

struct Focus {
    tick: i64,
    slot: u8,
}

fn slot_of(players: &[Value], index: Option<u64>) -> Option<u8> {
    let player = players.get(index? as usize)?;
    player.get("slot")?.as_u64().map(|slot| slot as u8)
}

fn voice_mask(mode: VoiceMode, player_slot: Option<u8>) -> u64 {
    match (mode, player_slot) {
        (VoiceMode::All, _) => u64::MAX,
        (VoiceMode::Player, Some(slot)) => 1u64 << (slot as u32 % 64),
        _ => 0,
    }
}

/// Builds the action file for a watch request. `highlights` is the server's
/// `/api/client/v1/matches/{id}/highlights` response (players, rounds, kills);
/// it may be `None` for a local demo the server has not parsed, in which case
/// only `Demo` and `Tick` without a player work.
pub fn build(mode: &WatchMode, highlights: Option<&Value>, options: Options) -> Result<ActionsFile> {
    let empty = Vec::new();
    let players = highlights
        .and_then(|h| h.get("players"))
        .and_then(Value::as_array)
        .unwrap_or(&empty);
    let mut file = ActionsFile::new();
    file.buttons_overlay(MIN_TICK, options.buttons_overlay);

    match mode {
        WatchMode::Demo => {
            let mask = if options.voices == VoiceMode::Off { 0 } else { u64::MAX };
            file.voices(MIN_TICK, mask);
        }
        WatchMode::Tick { tick, player } => {
            let slot = slot_of(players, player.map(u64::from));
            if player.is_some() && slot.is_none() {
                bail!("this match has no player slots; re-upload the demo to follow a player");
            }
            file.voices(MIN_TICK, voice_mask(options.voices, slot));
            let to = (*tick - options.before_seconds * options.tick_rate).max(0);
            file.go_to_tick(MIN_TICK, to);
            if let Some(slot) = slot {
                file.spec_player(to, slot);
            }
        }
        WatchMode::Highlights {
            player,
            deaths,
            perspective,
            rounds,
        } => {
            let highlights =
                highlights.ok_or_else(|| anyhow::anyhow!("highlights need a server-parsed match"))?;
            let own_slot = slot_of(players, Some(u64::from(*player)))
                .ok_or_else(|| {
                    anyhow::anyhow!(
                        "this match was parsed before player slots were recorded; re-upload the demo"
                    )
                })?;
            let enemy_view = perspective == "enemy";
            let focus = collect_focus(highlights, players, *player, *deaths, enemy_view, own_slot, rounds);
            if focus.is_empty() {
                bail!(if *deaths { "no deaths to show" } else { "no kills to show" });
            }
            file.voices(MIN_TICK, voice_mask(options.voices, Some(own_slot)));
            add_highlights(&mut file, &focus, options);
        }
    }
    Ok(file)
}

fn collect_focus(
    highlights: &Value,
    players: &[Value],
    player: u8,
    deaths: bool,
    enemy_view: bool,
    own_slot: u8,
    rounds: &[u16],
) -> Vec<Focus> {
    let empty = Vec::new();
    let kills = highlights
        .get("kills")
        .and_then(Value::as_array)
        .unwrap_or(&empty);
    let knife_rounds: Vec<u64> = highlights
        .get("rounds")
        .and_then(Value::as_array)
        .unwrap_or(&empty)
        .iter()
        .filter(|r| r.get("knifeRound").and_then(Value::as_bool) == Some(true))
        .filter_map(|r| r.get("number").and_then(Value::as_u64))
        .collect();
    let mut focus = Vec::new();
    for kill in kills {
        let round = kill.get("round").and_then(Value::as_u64).unwrap_or(0);
        if !rounds.is_empty() && !rounds.contains(&(round as u16)) {
            continue;
        }
        if rounds.is_empty() && knife_rounds.contains(&round) {
            continue;
        }
        let killer = kill.get("killer").and_then(Value::as_u64);
        let victim = kill.get("victim").and_then(Value::as_u64);
        let (me, other) = if deaths { (victim, killer) } else { (killer, victim) };
        // Skip suicides/world kills for highlights and team kills' odd cases.
        if me != Some(u64::from(player)) || (!deaths && other == me) {
            continue;
        }
        let slot = if enemy_view {
            slot_of(players, other).unwrap_or(own_slot)
        } else {
            own_slot
        };
        let tick = kill.get("tick").and_then(Value::as_i64).unwrap_or(0);
        focus.push(Focus { tick, slot });
    }
    focus.sort_by_key(|f| f.tick);
    focus
}

/// Same pacing as CS Demo Manager: jump before the first action, follow the
/// right player, skip ahead when the next action is far, stop after the last.
fn add_highlights(file: &mut ActionsFile, focus: &[Focus], options: Options) {
    let before = options.tick_rate * options.before_seconds.max(1);
    let after = options.tick_rate * options.after_seconds.max(1);
    let max_gap = (options.tick_rate * MAX_SECONDS_BETWEEN_ACTIONS).max(after);

    let first = &focus[0];
    let to = (first.tick - before).max(0);
    file.go_to_tick(0, to);
    file.spec_player(to, first.slot);

    for (index, action) in focus.iter().enumerate() {
        match focus.get(index + 1) {
            None => file.stop(action.tick + after),
            Some(next) if next.tick - action.tick > max_gap => {
                let to = next.tick - before;
                file.go_to_tick(action.tick + after, to);
                file.spec_player(to, next.slot);
            }
            Some(next) => {
                let tick = action.tick + (next.tick - action.tick) / 2;
                file.spec_player(tick, next.slot);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    fn options() -> Options {
        Options {
            tick_rate: 64,
            before_seconds: 4,
            after_seconds: 2,
            voices: VoiceMode::All,
            buttons_overlay: true,
        }
    }

    fn sample() -> Value {
        json!({
            "players": [
                {"index": 0, "name": "a", "slot": 3},
                {"index": 1, "name": "b", "slot": 7}
            ],
            "rounds": [{"number": 1, "knifeRound": false}],
            "kills": [
                {"round": 1, "tick": 5000, "killer": 0, "victim": 1},
                {"round": 1, "tick": 5200, "killer": 0, "victim": 1},
                {"round": 1, "tick": 20000, "killer": 1, "victim": 0}
            ]
        })
    }

    fn commands(file: &ActionsFile) -> Vec<(i64, String)> {
        file.actions.iter().map(|a| (a.tick, a.cmd.clone())).collect()
    }

    #[test]
    fn highlights_player_view() {
        let mode = WatchMode::Highlights {
            player: 0,
            deaths: false,
            perspective: "player".into(),
            rounds: vec![],
        };
        let file = build(&mode, Some(&sample()), options()).unwrap();
        let cmds = commands(&file);
        assert!(cmds.iter().any(|c| c.1 == "demo_gototick 4744"));
        assert!(cmds.iter().any(|c| c.1 == "spec_player 4"));
        assert!(cmds.iter().any(|c| c.1 == "tv_listen_voice_indices -1"));
        assert_eq!(cmds.last().unwrap(), &(5328, "disconnect".to_string()));
    }

    #[test]
    fn lowlights_enemy_view_follows_killer() {
        let mode = WatchMode::Highlights {
            player: 0,
            deaths: true,
            perspective: "enemy".into(),
            rounds: vec![],
        };
        let file = build(&mode, Some(&sample()), options()).unwrap();
        assert!(commands(&file).iter().any(|c| c.1 == "spec_player 8"));
    }

    #[test]
    fn player_voice_mask_uses_slot_bit() {
        assert_eq!(voice_mask(VoiceMode::Player, Some(3)), 8);
        assert_eq!(voice_mask(VoiceMode::Player, Some(40)), 1 << 40);
        assert_eq!(voice_mask(VoiceMode::Off, Some(3)), 0);
    }
}
