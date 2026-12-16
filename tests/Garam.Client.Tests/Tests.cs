using System.IO;
using System.Text.Json.Nodes;
using Xunit;

namespace Garam.Client.Tests;

public class ConfigTests
{
    [Theory]
    [InlineData("https://apps.example.com/garam/", "https://apps.example.com/garam")]
    [InlineData("apps.example.com/garam", "https://apps.example.com/garam")]
    [InlineData(" https://apps.example.com/garam/#library ", "https://apps.example.com/garam")]
    [InlineData("https://apps.example.com/garam/?x=1", "https://apps.example.com/garam")]
    [InlineData("127.0.0.1:3000", "http://127.0.0.1:3000")]
    [InlineData("localhost:3000/garam", "http://localhost:3000/garam")]
    [InlineData("http://10.0.0.5:3000", "http://10.0.0.5:3000")]
    public void ServerUrlKeepsProxyPath(string input, string expected) =>
        Assert.Equal(expected, Config.NormalizeServerUrl(input));

    [Theory]
    [InlineData("100.89.76.55:4000", true)]
    [InlineData("[::1]:4000", true)]
    [InlineData("100.89.76.55", false)]
    [InlineData("example.com:4000", false)]
    public void DirectAddressNeedsIpAndPort(string input, bool valid) =>
        Assert.Equal(valid, Config.TryParseSocketAddress(input, out _));

    [Fact]
    public void ConfigJsonIsCamelCaseWithoutEmptyToken()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new Config(), Json.Web);
        Assert.Contains("\"serverUrl\":", json);
        Assert.DoesNotContain("token", json);
        Assert.DoesNotContain("pendingUpdate", json);
    }
}

public class Cs2Tests
{
    [Fact]
    public void LaunchArgsAreQuoteFreeAndInsecure()
    {
        var args = Cs2.LaunchArgs(new Config(), @"C:\Demos\my demo.dem");
        Assert.Equal("-insecure", args[0]);
        var at = args.IndexOf("+playdemo");
        Assert.Equal("C:/Demos/my demo.dem", args[at + 1]);
    }

    [Fact]
    public void LibraryFoldersPreferTheCs2Library()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"garam-vdf-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(dir, "steamapps"));
        File.WriteAllText(Path.Combine(dir, "steamapps", "libraryfolders.vdf"),
            "\"libraryfolders\"\n{\n\t\"0\"\n\t{\n\t\t\"path\"\t\t\"C:\\\\Steam\"\n\t\t\"apps\"\n\t\t{\n\t\t\t\"228980\"\t\t\"1\"\n\t\t}\n\t}\n" +
            "\t\"1\"\n\t{\n\t\t\"path\"\t\t\"D:\\\\Lib\"\n\t\t\"apps\"\n\t\t{\n\t\t\t\"730\"\t\t\"1\"\n\t\t}\n\t}\n}\n");
        try
        {
            Assert.Equal(@"D:\Lib", Cs2.SteamLibraries(dir)[0]);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void PluginInstallPatchesAndRestoresGameinfo()
    {
        var cs2 = Path.Combine(Path.GetTempPath(), $"garam-cs2-{Guid.NewGuid():N}");
        var csgo = Path.Combine(cs2, "game", "csgo");
        Directory.CreateDirectory(csgo);
        const string original = "\"GameInfo\"\n{\n\tFileSystem\n\t{\n\t\tSearchPaths\n\t\t{\n\t\t\tGame\tcsgo\n\t\t}\n\t}\n}\n";
        File.WriteAllText(Path.Combine(csgo, "gameinfo.gi"), original);
        var dll = Path.Combine(cs2, "plugin.dll");
        File.WriteAllText(dll, "dll");
        try
        {
            Cs2.InstallPlugin(cs2, dll);
            Assert.Contains("Game\tcsgo/csdm\n\t\t\tGame\tcsgo", File.ReadAllText(Path.Combine(csgo, "gameinfo.gi")));
            Assert.True(Cs2.PluginInstalled(cs2));
            Cs2.UninstallPlugin(cs2);
            Assert.Equal(original, File.ReadAllText(Path.Combine(csgo, "gameinfo.gi")));
            Assert.False(Cs2.PluginInstalled(cs2));
        }
        finally
        {
            Directory.Delete(cs2, true);
        }
    }
}

public class PlaybackTests
{
    private static readonly PlaybackOptions Options = new(64, 4, 2, VoiceMode.All, true, true, false);

    private static JsonNode Sample() => JsonNode.Parse("""
        {
          "players": [{"index": 0, "name": "a", "slot": 3}, {"index": 1, "name": "b", "slot": 7}],
          "rounds": [{"number": 1, "knifeRound": false}],
          "kills": [
            {"round": 1, "tick": 5000, "killer": 0, "victim": 1},
            {"round": 1, "tick": 5200, "killer": 0, "victim": 1},
            {"round": 1, "tick": 20000, "killer": 1, "victim": 0}
          ]
        }
        """)!;

    private static List<(long, string)> Commands(ActionsFile file) => file.Actions.Select(a => (a.Tick, a.Cmd)).ToList();

    [Fact]
    public void HighlightsPlayerView()
    {
        var cmds = Commands(Playback.Build(new WatchMode.Highlights(0, false, "player", []), Sample(), Options));
        Assert.Contains(cmds, c => c.Item2 == "demo_gototick 4744");
        Assert.Contains(cmds, c => c.Item2 == "spec_player 4");
        Assert.Contains(cmds, c => c.Item2 == "tv_listen_voice_indices -1");
        Assert.Equal((5328L, "disconnect"), cmds[^1]);
    }

    [Fact]
    public void LowlightsEnemyViewFollowsKiller()
    {
        var cmds = Commands(Playback.Build(new WatchMode.Highlights(0, true, "enemy", []), Sample(), Options));
        Assert.Contains(cmds, c => c.Item2 == "spec_player 8");
    }

    [Fact]
    public void PlayerRoundsPlayUntilDeathOrRoundEnd()
    {
        var highlights = JsonNode.Parse("""
            {
              "players": [{"index": 0, "name": "a", "slot": 3}, {"index": 1, "name": "b", "slot": 7}],
              "rounds": [
                {"number": 1, "startTick": 1, "liveTick": 1000, "endTick": 3000, "knifeRound": true},
                {"number": 2, "startTick": 4000, "liveTick": 5000, "endTick": 9000, "knifeRound": false},
                {"number": 3, "startTick": 10000, "liveTick": 11000, "endTick": 15000, "knifeRound": false}
              ],
              "kills": [
                {"round": 2, "tick": 6000, "killer": 1, "victim": 0},
                {"round": 3, "tick": 12000, "killer": 0, "victim": 1}
              ]
            }
            """)!;
        // Round 2: dies at 6000. Round 3: survives until the round ends.
        Assert.Equal([new Segment(4744, 6128), new Segment(10744, 15128)], Playback.PlayerRoundSegments(highlights, 0, 0, Options));

        var mode = WatchMode.Parse(JsonNode.Parse("""{"kind": "playerRounds", "player": 0}"""));
        var cmds = Commands(Playback.Build(mode, highlights, Options));
        Assert.Contains((96L, "demo_gototick 4744"), cmds);
        Assert.Contains((6128L, "demo_gototick 10744"), cmds);
        Assert.Contains((10744L, "spec_player 4"), cmds);
        Assert.Equal((15128L, "disconnect"), cmds[^1]);

        // The UI sends camelCase.
        Assert.Equal(new WatchMode.PlayerRounds(0, 3), WatchMode.Parse(JsonNode.Parse("""{"kind": "playerRounds", "player": 0, "fromRound": 3}""")));
        // Starting from round 3 skips round 2.
        Assert.Single(Playback.PlayerRoundSegments(highlights, 0, 3, Options));
    }

    [Fact]
    public void PlayerVoiceMaskUsesSlotBit()
    {
        Assert.Equal(8UL, Playback.VoiceMask(VoiceMode.Player, 3));
        Assert.Equal(1UL << 40, Playback.VoiceMask(VoiceMode.Player, 40));
        Assert.Equal(0UL, Playback.VoiceMask(VoiceMode.Off, 3));
    }

    [Fact]
    public void MutedPlayersAreLeftOutOfTheVoiceMask()
    {
        // Player 1 (slot 7) muted: everyone else is still heard.
        var cmds = Commands(Playback.Build(new WatchMode.Highlights(0, false, "player", []), Sample(), Options with { MutedPlayers = [1] }));
        Assert.Contains(cmds, c => c.Item2 == "tv_listen_voice_indices -129");
        Assert.Contains(cmds, c => c.Item2 == "tv_listen_voice_indices_h -1");

        // Muting the only player let through leaves nobody.
        var only = Options with { Voices = VoiceMode.Player, MutedPlayers = [0] };
        cmds = Commands(Playback.Build(new WatchMode.Highlights(0, false, "player", []), Sample(), only));
        Assert.Contains(cmds, c => c.Item2 == "tv_listen_voice_indices 0");

        // The whole demo too, when the player slots are known.
        cmds = Commands(Playback.Build(new WatchMode.Demo(), Sample(), Options with { MutedPlayers = [0, 1] }));
        Assert.Contains(cmds, c => c.Item2 == "tv_listen_voice_indices -137");
    }

    [Fact]
    public void ActionsFileUsesThePluginFormat()
    {
        var demo = Path.Combine(Path.GetTempPath(), $"garam-{Guid.NewGuid():N}.dem");
        var file = new ActionsFile();
        file.Stop(200);
        var path = file.Write(demo);
        try
        {
            Assert.Equal(demo + ".json", path);
            var json = JsonNode.Parse(File.ReadAllText(path))!;
            Assert.Equal("disconnect", json[0]!["actions"]![0]!["cmd"]!.GetValue<string>());
            Assert.Equal(200, json[0]!["actions"]![0]!["tick"]!.GetValue<long>());
        }
        finally
        {
            File.Delete(path);
        }
    }
}

public class UpdaterTests
{
    [Fact]
    public void ParsesReleaseTags()
    {
        Assert.Equal(new SemVer(0, 1, 9), Updater.ParseTag("v0.1.9"));
        Assert.Equal(new SemVer(1, 2, 3), Updater.ParseTag("1.2.3"));
        Assert.Throws<AppException>(() => Updater.ParseTag("release"));
    }

    [Fact]
    public void ComparesVersions()
    {
        Assert.True(new SemVer(0, 2, 0).CompareTo(new SemVer(0, 1, 9)) > 0);
        Assert.True(new SemVer(1, 0, 0, "rc.1").CompareTo(new SemVer(1, 0, 0)) < 0);
        Assert.True(new SemVer(1, 0, 0, "rc.2").CompareTo(new SemVer(1, 0, 0, "rc.10")) < 0);
        Assert.Equal(0, new SemVer(1, 0, 0).CompareTo(new SemVer(1, 0, 0)));
    }

    [Fact]
    public void PicksTheX64SetupAsset()
    {
        var assets = new[] { "Garam-0.1.9-windows-x64.zip", "Garam_0.1.9_arm64-setup.exe", "Garam_0.1.9_x64-setup.exe" }
            .Select(name => (JsonNode)new JsonObject { ["name"] = name });
        Assert.Equal("Garam_0.1.9_x64-setup.exe", J.Str(Updater.PickInstaller(assets), "name"));
    }

    [Fact]
    public void ParsesGithubAssetDigests()
    {
        Assert.Equal("4440c6eaba7e86fa8d6caad63355ac51d433be7fb8be133321b33dd43220bd95",
            Updater.ParseSha256("sha256:4440C6EABA7E86FA8D6CAAD63355AC51D433BE7FB8BE133321B33DD43220BD95"));
        Assert.Null(Updater.ParseSha256("md5:abc"));
        Assert.Null(Updater.ParseSha256("not-a-hash"));
    }

    [Fact]
    public void KeepsInstallerFileNamesSafe()
    {
        Assert.Equal("Garam_0.1.9_x64-setup.exe", Updater.SafeFileName("Garam_0.1.9_x64-setup.exe"));
        Assert.Equal("someone_else_s.exe", Updater.SafeFileName("../someone else's.exe"));
        Assert.Equal("Garam-update-setup.exe", Updater.SafeFileName("notes.txt"));
    }

    [Fact]
    public void CommitsAreNewestFirstAndUseTheSubject()
    {
        var commits = Updater.ParseCommits(JsonNode.Parse("""
            {"commits": [
              {"sha": "aaa", "commit": {"message": "old\nmore detail", "author": {"name": "A"}}, "author": {"login": "alice"}},
              {"sha": "bbb", "commit": {"message": "new", "author": {"name": "B"}}}
            ]}
            """));
        Assert.Equal("bbb", commits[0].Sha);
        Assert.Equal("new", commits[0].Message);
        Assert.Equal("B", commits[0].Author);
        Assert.Equal("old", commits[1].Message);
        Assert.Equal("alice", commits[1].Author);
    }
}
