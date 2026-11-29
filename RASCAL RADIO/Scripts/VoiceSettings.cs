using Godot;

// A separate "Voice" audio bus, so the tutorial voiceovers (assets/voices) can be muted on their own.
// The radio settings' voiceBtn toggles it; the choice is saved between sessions.
// Any other voice player in the game can use it too:  new AudioStreamPlayer { Bus = VoiceSettings.EnsureBus() }
public static class VoiceSettings
{
    public const string BusName = "Voice";
    private const string SavePath = "user://voice_settings.cfg";

    private static bool _loaded;
    private static bool _muted;

    public static bool Muted
    {
        get { EnsureBus(); return _muted; }
    }

    // Creates the bus if it doesn't exist yet, applies the saved mute state, and returns the bus name.
    public static string EnsureBus()
    {
        if (!_loaded)
        {
            _loaded = true;
            var cfg = new ConfigFile();
            if (cfg.Load(SavePath) == Error.Ok)
                _muted = cfg.GetValue("voice", "muted", false).AsBool();
        }

        int idx = AudioServer.GetBusIndex(BusName);
        if (idx < 0)
        {
            AudioServer.AddBus();
            idx = AudioServer.BusCount - 1;
            AudioServer.SetBusName(idx, BusName);
            AudioServer.SetBusSend(idx, "Master");   // the master volume slider still applies
        }
        AudioServer.SetBusMute(idx, _muted);
        AudioBalance.Apply();   // compressor + limiter on voices, music ducking, master limiter (only added once)
        return BusName;
    }

    public static void SetMuted(bool muted)
    {
        EnsureBus();
        _muted = muted;
        AudioServer.SetBusMute(AudioServer.GetBusIndex(BusName), muted);

        var cfg = new ConfigFile();
        cfg.Load(SavePath);   // keep anything else in the file
        cfg.SetValue("voice", "muted", muted);
        cfg.Save(SavePath);
    }
}