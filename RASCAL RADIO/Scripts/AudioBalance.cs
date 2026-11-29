using Godot;

// Keeps the audio balanced so nothing is too loud or too quiet:
//  - Voice bus : left untouched (no compressor / limiter), voices play exactly as recorded.
//  - Music bus : ducks (gets quieter) by itself whenever someone is talking, then comes back.
//  - Master    : a limiter so nothing ever clips, even with everything playing at once.
// Applied once, automatically, the first time the Voice bus is created (see VoiceSettings.EnsureBus).
// Tune the numbers below. They only apply when the effects are first created (restart the game to hear changes).
public static class AudioBalance
{
    // ---- music ducking ----
    public const string MusicBusName = "Music";    // only used if a bus with this name exists
    public static float DuckThresholdDb = -25f;    // how quiet a voice can be and still duck the music
    public static float DuckRatio = 4f;            // higher = music is lowered more while someone talks
    public static float DuckReleaseMs = 800f;      // how slowly the music comes back after the voice stops

    public static void Apply()
    {
        int voice = AudioServer.GetBusIndex(VoiceSettings.BusName);
        // music gets out of the way of the voice (sidechain: the compressor listens to the Voice bus)
        int music = AudioServer.GetBusIndex(MusicBusName);
        if (voice >= 0 && music >= 0 && !Has<AudioEffectCompressor>(music))
        {
            AudioServer.AddBusEffect(music, new AudioEffectCompressor
            {
                Threshold = DuckThresholdDb,
                Ratio = DuckRatio,
                AttackUs = 200f,
                ReleaseMs = DuckReleaseMs,
                Sidechain = VoiceSettings.BusName
            });
        }

        // safety net on the master bus
        if (!Has<AudioEffectLimiter>(0))
            AudioServer.AddBusEffect(0, new AudioEffectLimiter { CeilingDb = -1f, ThresholdDb = 0f });
    }

    private static bool Has<T>(int bus) where T : AudioEffect
    {
        for (int i = 0; i < AudioServer.GetBusEffectCount(bus); i++)
            if (AudioServer.GetBusEffect(bus, i) is T) return true;
        return false;
    }
}