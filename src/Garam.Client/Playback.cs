// Playback action files (<demo>.dem.json) read by the CS2 plugin.
//
// The format is CS Demo Manager's: an array of sequences, each a list of {tick, cmd} actions
// the plugin runs when the demo reaches that tick. The highlight logic mirrors CS Demo
// Manager's player highlights/lowlights.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace Garam.Client;

public sealed record PlaybackAction(long Tick, string Cmd);

public sealed class ActionsFile(ulong mutedVoices = 0)
{
    /// <summary>Commands earlier than ~1.5 s may be skipped after demo_gototick 0.</summary>
    public const long MinTick = 96;

    public List<PlaybackAction> Actions { get; } = [];

    private void Push(long tick, string cmd) => Actions.Add(new PlaybackAction(Math.Max(tick, MinTick), cmd));

    public void GoToTick(long at, long to) => Push(at, $"demo_gototick {Math.Max(to, 0)}");

    /// <summary>
    /// spec_player takes the controller entity index (slot + 1); spec_mode 1 (first person)
    /// must come first or it may be ignored.
    /// </summary>
    public void SpecPlayer(long tick, byte slot)
    {
        Push(tick, "spec_mode 1");
        Push(tick, $"spec_player {slot + 1}");
    }

    /// <summary>tv_listen_voice_indices[_h] are a 64-bit mask of player slots.</summary>
    public void Voices(long tick, ulong mask)
    {
        // Players muted by the user stay silent whatever the voice mode lets through.
        mask &= ~mutedVoices;
        Push(tick, $"tv_listen_voice_indices {unchecked((int)(uint)mask)}");
        Push(tick, $"tv_listen_voice_indices_h {unchecked((int)(uint)(mask >> 32))}");
    }

    public void ButtonsOverlay(long tick, bool on) => Push(tick, $"csdm_buttons_overlay {(on ? 1 : 0)}");

    /// <summary>The speed graph needs the Garam build of the plugin; the original CS Demo Manager one ignores the unknown convar.</summary>
    public void SpeedOverlay(long tick, bool on) => Push(tick, $"csdm_speed_overlay {(on ? 1 : 0)}");

    /// <summary>Draws the overlays in Garam's overlay window instead of over the game. Needs the Garam build of the plugin.</summary>
    public void OverlayWindow(long tick, bool on) => Push(tick, $"csdm_overlay_window {(on ? 1 : 0)}");

    public void Stop(long tick) => Push(tick, "disconnect");

    public string Write(string demo)
    {
        var path = demo + ".json";
        var sequences = new[] { new { actions = Actions.Select(a => new { tick = a.Tick, cmd = a.Cmd }) } };
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(sequences, Json.Pretty));
        return path;
    }
}

// ---- Requests from the UI ---------------------------------------------------

public abstract record WatchMode
{
    /// <summary>Play from the start.</summary>
    public sealed record Demo : WatchMode;

    /// <summary>Jump to a tick, optionally following a player.</summary>
    public sealed record Tick(long At, int? Player) : WatchMode;

    /// <summary>
    /// The player's kills (highlights) or deaths (lowlights), seen from their own camera
    /// (player) or their opponent's (enemy). Restricted to <paramref name="Rounds"/> unless empty.
    /// </summary>
    public sealed record Highlights(int Player, bool Deaths, string Perspective, IReadOnlyList<long> Rounds) : WatchMode;

    /// <summary>
    /// Every round from the player's camera, each until they die or the round ends, then on
    /// to the next round. Knife rounds are skipped.
    /// </summary>
    public sealed record PlayerRounds(int Player, long? FromRound) : WatchMode;

    /// <summary>Reads the UI's {"kind": ...} object.</summary>
    public static WatchMode Parse(JsonNode? node)
    {
        var kind = J.Str(node, "kind");
        int Player() => (int)(J.Long(node, "player") ?? throw new AppException("the watch request has no player"));
        return kind switch
        {
            "demo" => new Demo(),
            "tick" => new Tick(J.Long(node, "tick") ?? throw new AppException("the watch request has no tick"),
                J.Long(node, "player") is { } p ? (int)p : null),
            "highlights" => new Highlights(Player(), J.Bool(node, "deaths") ?? false, J.Str(node, "perspective") ?? "player",
                node?["rounds"] is JsonArray rounds ? rounds.Select(r => J.Long(r) ?? 0).ToList() : []),
            "playerRounds" => new PlayerRounds(Player(), J.Long(node, "fromRound")),
            _ => throw new AppException($"unknown watch mode \"{kind}\""),
        };
    }
}

public enum VoiceMode { All, Player, Off }

public sealed record PlaybackOptions(
    long TickRate,
    long BeforeSeconds,
    long AfterSeconds,
    VoiceMode Voices,
    bool ButtonsOverlay,
    bool SpeedOverlay,
    bool OverlayWindow,
    IReadOnlyCollection<long>? MutedPlayers = null)
{
    public static VoiceMode ParseVoices(string value) => value switch
    {
        "player" => VoiceMode.Player,
        "off" => VoiceMode.Off,
        _ => VoiceMode.All,
    };
}

/// <summary>One stretch of a round to play: [Start, End) in demo ticks.</summary>
public sealed record Segment(long Start, long End);

public static class Playback
{
    /// <summary>Actions further apart than this are joined by a skip instead of playing through the gap.</summary>
    private const long MaxSecondsBetweenActions = 15;

    private sealed record Focus(long Tick, byte Slot);

    private static byte? SlotOf(JsonArray players, long? index)
    {
        if (index is not { } i || i < 0 || i >= players.Count) return null;
        return J.Long(players[(int)i], "slot") is { } slot && slot >= 0 ? unchecked((byte)slot) : null;
    }

    internal static ulong VoiceMask(VoiceMode mode, byte? playerSlot) => (mode, playerSlot) switch
    {
        (VoiceMode.All, _) => ulong.MaxValue,
        (VoiceMode.Player, { } slot) => 1UL << (slot % 64),
        _ => 0,
    };

    /// <summary>The voice slots of the players the user muted for this match.</summary>
    internal static ulong MutedMask(JsonArray players, IReadOnlyCollection<long>? muted)
    {
        var mask = 0UL;
        foreach (var index in muted ?? [])
            if (SlotOf(players, index) is { } slot) mask |= 1UL << (slot % 64);
        return mask;
    }

    private const string NoSlots = "this match was parsed before player slots were recorded; re-upload the demo";

    /// <summary>
    /// Builds the action file for a watch request. <paramref name="highlights"/> is the
    /// server's /api/client/v1/matches/{id}/highlights response (players, rounds, kills); it
    /// may be null for a local demo the server has not parsed, in which case only Demo and
    /// Tick without a player work.
    /// </summary>
    public static ActionsFile Build(WatchMode mode, JsonNode? highlights, PlaybackOptions options)
    {
        var players = highlights?["players"] as JsonArray ?? [];
        var file = new ActionsFile(MutedMask(players, options.MutedPlayers));
        file.ButtonsOverlay(ActionsFile.MinTick, options.ButtonsOverlay);
        file.SpeedOverlay(ActionsFile.MinTick, options.SpeedOverlay);
        file.OverlayWindow(ActionsFile.MinTick, options.OverlayWindow);

        switch (mode)
        {
            case WatchMode.Demo:
                file.Voices(ActionsFile.MinTick, options.Voices == VoiceMode.Off ? 0 : ulong.MaxValue);
                break;

            case WatchMode.Tick tick:
            {
                var slot = SlotOf(players, tick.Player);
                if (tick.Player is not null && slot is null)
                    throw new AppException("this match has no player slots; re-upload the demo to follow a player");
                file.Voices(ActionsFile.MinTick, VoiceMask(options.Voices, slot));
                var to = Math.Max(tick.At - options.BeforeSeconds * options.TickRate, 0);
                file.GoToTick(ActionsFile.MinTick, to);
                if (slot is { } s) file.SpecPlayer(to, s);
                break;
            }

            case WatchMode.Highlights h:
            {
                if (highlights is null) throw new AppException("highlights need a server-parsed match");
                var ownSlot = SlotOf(players, h.Player) ?? throw new AppException(NoSlots);
                var focus = CollectFocus(highlights, players, h.Player, h.Deaths, h.Perspective == "enemy", ownSlot, h.Rounds);
                if (focus.Count == 0) throw new AppException(h.Deaths ? "no deaths to show" : "no kills to show");
                file.Voices(ActionsFile.MinTick, VoiceMask(options.Voices, ownSlot));
                AddHighlights(file, focus, options);
                break;
            }

            case WatchMode.PlayerRounds pr:
            {
                if (highlights is null) throw new AppException("player rounds need a server-parsed match");
                var slot = SlotOf(players, pr.Player) ?? throw new AppException(NoSlots);
                var segments = PlayerRoundSegments(highlights, pr.Player, pr.FromRound ?? 0, options);
                if (segments.Count == 0) throw new AppException("no rounds to show");
                file.Voices(ActionsFile.MinTick, VoiceMask(options.Voices, slot));
                AddSegments(file, segments, slot);
                break;
            }
        }
        return file;
    }

    /// <summary>
    /// For each round from <paramref name="fromRound"/> on (knife rounds skipped): from a few
    /// seconds before freeze time ends until shortly after the player's death, or shortly
    /// after the round ends if they survive.
    /// </summary>
    internal static List<Segment> PlayerRoundSegments(JsonNode highlights, int player, long fromRound, PlaybackOptions options)
    {
        var rounds = highlights["rounds"] as JsonArray ?? [];
        var kills = highlights["kills"] as JsonArray ?? [];
        var before = options.TickRate * Math.Max(options.BeforeSeconds, 1);
        var after = options.TickRate * Math.Max(options.AfterSeconds, 1);

        var segments = new List<Segment>();
        foreach (var round in rounds)
        {
            var number = J.Long(round, "number") ?? 0;
            if (number < fromRound || J.Bool(round, "knifeRound") == true) continue;
            if (J.Long(round, "startTick") is not { } startTick || J.Long(round, "endTick") is not { } endTick) continue;
            var live = J.Long(round, "liveTick") ?? startTick;
            var death = kills
                .Where(k => J.Long(k, "round") == number && J.Long(k, "victim") == player)
                .Select(k => J.Long(k, "tick"))
                .Where(t => t is not null)
                .Min();
            var start = Math.Max(Math.Max(live - before, startTick), 0);
            var end = (death ?? endTick) + after;
            if (end > start) segments.Add(new Segment(start, end));
        }
        return segments.OrderBy(s => s.Start).ToList();
    }

    /// <summary>
    /// Plays each segment in turn, jumping between them and re-locking the camera after every
    /// jump (CS2 switches spectator target on death and round start).
    /// </summary>
    private static void AddSegments(ActionsFile file, List<Segment> segments, byte slot)
    {
        file.GoToTick(0, segments[0].Start);
        file.SpecPlayer(segments[0].Start, slot);
        for (var i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            if (i + 1 >= segments.Count)
            {
                file.Stop(segment.End);
                continue;
            }
            var next = segments[i + 1];
            // Overlapping or touching stretches: keep playing, just re-lock.
            if (next.Start > segment.End) file.GoToTick(segment.End, next.Start);
            file.SpecPlayer(next.Start, slot);
        }
    }

    private static List<Focus> CollectFocus(JsonNode highlights, JsonArray players, int player, bool deaths,
        bool enemyView, byte ownSlot, IReadOnlyList<long> rounds)
    {
        var kills = highlights["kills"] as JsonArray ?? [];
        var knifeRounds = (highlights["rounds"] as JsonArray ?? [])
            .Where(r => J.Bool(r, "knifeRound") == true)
            .Select(r => J.Long(r, "number"))
            .Where(n => n is not null)
            .ToHashSet();
        var focus = new List<Focus>();
        foreach (var kill in kills)
        {
            var round = J.Long(kill, "round") ?? 0;
            if (rounds.Count > 0 && !rounds.Contains(round)) continue;
            if (rounds.Count == 0 && knifeRounds.Contains(round)) continue;
            var killer = J.Long(kill, "killer");
            var victim = J.Long(kill, "victim");
            var (me, other) = deaths ? (victim, killer) : (killer, victim);
            // Skip suicides/world kills for highlights and team kills' odd cases.
            if (me != player || (!deaths && other == me)) continue;
            var slot = enemyView ? SlotOf(players, other) ?? ownSlot : ownSlot;
            focus.Add(new Focus(J.Long(kill, "tick") ?? 0, slot));
        }
        return focus.OrderBy(f => f.Tick).ToList();
    }

    /// <summary>
    /// Same pacing as CS Demo Manager: jump before the first action, follow the right player,
    /// skip ahead when the next action is far, stop after the last.
    /// </summary>
    private static void AddHighlights(ActionsFile file, List<Focus> focus, PlaybackOptions options)
    {
        var before = options.TickRate * Math.Max(options.BeforeSeconds, 1);
        var after = options.TickRate * Math.Max(options.AfterSeconds, 1);
        var maxGap = Math.Max(options.TickRate * MaxSecondsBetweenActions, after);

        var first = focus[0];
        var to = Math.Max(first.Tick - before, 0);
        file.GoToTick(0, to);
        file.SpecPlayer(to, first.Slot);

        for (var i = 0; i < focus.Count; i++)
        {
            var action = focus[i];
            if (i + 1 >= focus.Count)
            {
                file.Stop(action.Tick + after);
                continue;
            }
            var next = focus[i + 1];
            if (next.Tick - action.Tick > maxGap)
            {
                var jump = next.Tick - before;
                file.GoToTick(action.Tick + after, jump);
                file.SpecPlayer(jump, next.Slot);
            }
            else
            {
                file.SpecPlayer(action.Tick + (next.Tick - action.Tick) / 2, next.Slot);
            }
        }
    }
}

/// <summary>Lenient readers for server JSON.</summary>
internal static class J
{
    public static long? Long(JsonNode? node, string key) => Long(node is JsonObject obj ? obj[key] : null);

    public static long? Long(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<long>(out var number) ? number : null;

    public static bool? Bool(JsonNode? node, string key) =>
        node is JsonObject obj && obj[key] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    public static string? Str(JsonNode? node, string key) => ServerApi.Str(node, key);
}
