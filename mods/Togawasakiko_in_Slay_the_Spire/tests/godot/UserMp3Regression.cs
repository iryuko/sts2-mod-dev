using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Unlocks;
using Togawasakiko_in_Slay_the_Spire;

internal static class UserMp3Regression
{
    internal static void Run(Node host)
    {
        var assembly = typeof(TogawasakikoMod).Assembly;
        var injector = assembly.GetType("Togawasakiko_in_Slay_the_Spire.JukeboxRunInjector", true)!;
        var character = assembly.GetType("Togawasakiko_in_Slay_the_Spire.Togawasakiko", true)!;
        Player player = Player.CreateForNewRun(ModelDb.GetById<CharacterModel>(ModelDb.GetId(character)), UnlockState.all, 1);
        var state = AccessTools.Property(typeof(RunManager), "State");
        var previousState = state.GetValue(RunManager.Instance);
        var previousIdentity = LocalContext.NetId;

        const string hostName = "Togawasakiko Resource Lifecycle Regression";
        Require(ProjectSettings.GetSetting("application/config/name").AsString() == hostName &&
                Path.GetFileName(OS.GetUserDataDir()) == hostName, "Refusing to write outside the native test host.");
        string music = ProjectSettings.GlobalizePath("user://Togawasakiko/music");
        string parent = Directory.CreateDirectory(Path.GetDirectoryName(music)!).FullName;
        string owned = Directory.CreateDirectory(Path.Combine(parent, Guid.NewGuid().ToString("N"))).FullName;
        // Claim an empty library exclusively; never clear a developer's files or a concurrent run.
        try { Directory.Move(owned, music); }
        finally { if (Directory.Exists(owned)) Directory.Delete(owned); }

        using var ui = new Control();
        int bus = AudioServer.BusCount;
        AudioServer.AddBus();
        AudioServer.SetBusName(bus, "Bgm");
        AudioServer.SetBusVolumeDb(bus, -7f);
        try
        {
            host.AddChild(ui);
            state.SetValue(RunManager.Instance, RunState.CreateForTest([player], seed: "USERMP3"));
            LocalContext.NetId = player.NetId;
            bool injected = (bool)AccessTools.Method(injector, "TryInjectIntoGlobalUi").Invoke(null, [ui])!;
            Require(injected, "No bundled or local audio: the Sakiko run must still inject the jukebox.");
            T ControlNamed<T>(string name) where T : Control =>
                ui.FindChild(name, recursive: true, owned: false) as T ?? throw new Exception($"Missing jukebox control: {name}");
            ControlNamed<Button>("ToggleButton").EmitSignal(BaseButton.SignalName.Pressed);
            var folder = ControlNamed<Button>("OpenMusicFolder");
            var refresh = ControlNamed<Button>("RefreshTracks");
            Require(folder.IsVisibleInTree() && !folder.Disabled && refresh.IsVisibleInTree() && !refresh.Disabled,
                "Folder and refresh actions must remain available in an empty library.");
            // Deliberately never emit folder.Pressed: it opens the system file manager.
            var selector = ControlNamed<OptionButton>("TrackSelector");
            Require(selector.ItemCount == 1 && selector.Selected == 0 && selector.GetItemText(0) == "Off (null)",
                "Expected only the selected Off option with no audio.");
            GD.Print("PASS empty no-audio library exposes Off and both jukebox actions");

            string tone = Path.Combine(music, "little_Tone.mP3");
            byte[] fixture = File.ReadAllBytes(System.Environment.GetEnvironmentVariable("SAKIKO_TEST_MP3")
                ?? throw new InvalidOperationException("Use test-togawasakiko-resources.sh to generate the test tone."));
            File.WriteAllBytes(tone, fixture);
            foreach (string name in new[] { ".hidden.mp3", "wrong.wav", "wrong.ogg", "almost.mp3.txt" })
                File.WriteAllBytes(Path.Combine(music, name), fixture);
            string nested = Directory.CreateDirectory(Path.Combine(music, "directory.mp3")).FullName;
            File.WriteAllBytes(Path.Combine(nested, "nested.mp3"), fixture);
            void Refresh() => refresh.EmitSignal(BaseButton.SignalName.Pressed);
            string[] Labels() => Enumerable.Range(0, selector.ItemCount).Select(selector.GetItemText).ToArray();
            Refresh();
            Refresh();
            Require(!selector.Disabled && Labels().SequenceEqual(["Off (null)", "little_Tone"]),
                $"Expected only Off and the exact top-level MP3 basename after two refreshes; got {string.Join(", ", Labels())}.");
            GD.Print("PASS refresh scans only top-level nonhidden MP3s without duplicating entries");

            void Select(int index)
            {
                selector.Select(index);
                selector.EmitSignal(OptionButton.SignalName.ItemSelected, (long)index);
            }
            Select(1);
            var audio = host.GetTree().Root.GetNode<AudioStreamPlayer>("TogawasakikoJukeboxAudioPlayer");
            Require(audio.Playing && audio.Stream is AudioStreamMP3 mp3 && mp3.GetLength() > 0 &&
                    mp3.Data.SequenceEqual(fixture), "Selected user MP3 is not playing its fixture stream.");
            var volume = ControlNamed<Godot.Range>("VolumeSlider");
            volume.Value = 37;
            var active = audio.Stream;
            string alpha = Path.Combine(music, "Alpha.mp3");
            File.WriteAllBytes(alpha, fixture);
            Refresh();
            Require(Labels().Length == 3 && Labels().Contains("Alpha") && selector.GetItemText(selector.Selected) == "little_Tone" &&
                    audio.Playing && audio.Stream == active && volume.Value == 37 && Mathf.IsEqualApprox(audio.VolumeLinear, 0.37f),
                "Adding another track and refreshing must retain the active MP3, selection and volume.");
            Require(AudioServer.GetBusVolumeDb(bus) <= -79f, "Active MP3 did not suppress native BGM.");
            GD.Print("PASS user MP3 plays and refresh retains its selection and gain");

            File.Delete(alpha);
            Select(Array.IndexOf(Labels(), "Alpha"));
            Require(selector.GetItemText(selector.Selected) == "little_Tone" && audio.Playing && audio.Stream == active &&
                    ControlNamed<Label>("StatusLabel").Text.Contains("Alpha", StringComparison.Ordinal),
                "Choosing an MP3 deleted since the scan must report the failed choice and keep the current track.");
            GD.Print("PASS selecting a disappeared user MP3 preserves active playback");
            File.WriteAllBytes(alpha, fixture);
            File.Delete(tone);
            Refresh();
            Require(Labels().SequenceEqual(["Off (null)", "Alpha"]) && selector.Selected == 0 && !audio.Playing &&
                    audio.Stream == null && Mathf.IsEqualApprox(AudioServer.GetBusVolumeDb(bus), -7f),
                "Removing the active MP3 must return to Off, release playback and restore native BGM.");
            GD.Print("PASS removing the active user MP3 restores Off and native BGM");

            // Mount a same-label bundled entry after selecting the user file. No modification of res:// on disk.
            Select(1);
            active = audio.Stream;
            Require(active is AudioStreamMP3 && audio.Playing, "Expected the remaining user MP3 to play.");
            string pack = Path.Combine(music, "duplicate.pck");
            using (var packer = new PckPacker())
            {
                Require(packer.PckStart(pack) == Error.Ok &&
                        packer.AddFile("res://audio/music/tracks/alpha.mp3", alpha) == Error.Ok &&
                        packer.Flush() == Error.Ok, "Could not build the duplicate-label fixture pack.");
            }
            Require(ProjectSettings.LoadResourcePack(pack), "Could not mount the duplicate-label fixture pack.");
            Refresh();
            Require(Labels().SequenceEqual(["Off (null)", "Alpha", "Alpha"]) && selector.Selected > 0 &&
                    audio.Stream == active && audio.Playing, "Refresh must retain both sources with the same label.");
            File.Delete(alpha);
            Refresh();
            Require(Labels().SequenceEqual(["Off (null)", "Alpha"]) && selector.Selected == 0 &&
                    !audio.Playing && Mathf.IsEqualApprox(AudioServer.GetBusVolumeDb(bus), -7f),
                "A same-label bundled track must not take over when the active user file disappears.");
            GD.Print("PASS same-label user and bundled MP3s retain independent identity");
        }
        finally
        {
            AccessTools.Method(injector, "StopPlaybackForRunExit").Invoke(null, null);
            ui.Free();
            AudioServer.RemoveBus(bus);
            state.SetValue(RunManager.Instance, previousState);
            LocalContext.NetId = previousIdentity;
            Directory.Delete(music, recursive: true);
        }
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }
}
