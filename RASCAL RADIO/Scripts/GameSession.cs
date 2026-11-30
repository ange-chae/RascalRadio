using Godot;
using RascalRadio.Core.Models;
using RascalRadio.Core.Systems;
using System;
using System.Collections.Generic;
using System.Text;

// AUTOLOAD (Project Settings > Globals > Autoload, name: GameSession).
// The HOST owns the real state. Clients only send requests (RpcId(1, ...)),
// and the host replies with Authority RPCs that every peer applies locally.
public partial class GameSession : Node
{
    public int StepSubs => StepChanged?.GetInvocationList().Length ?? 0;
    public int CallerSubs => CallerChanged?.GetInvocationList().Length ?? 0;
    public static GameSession Instance { get; private set; }
    public const string PartyScenePath = "res://scenes/player_lists.tscn";
    private int _liveMask;          // bit per TaskKind that is currently live (same on every peer)
    private double _spawnTimer = -1;
    private static readonly TaskKind[] ModuleKinds = { TaskKind.Keypad, TaskKind.Piano, TaskKind.Soundboard, TaskKind.Memory };
    public bool IsModuleLive(TaskKind k) => (_liveMask & (1 << (int)k)) != 0;
    private int LiveCount() => System.Numerics.BitOperations.PopCount((uint)_liveMask);
    public readonly List<LevelTask> Tasks = new();
    public bool LevelFinished { get; private set; }
    public bool Ended => GameOver || LevelFinished;
    public string FlippedModule { get; private set; } = "";
    public event Action TasksChanged;
    public event Action FlipChanged;
    private Node _endScreen;

    public int FaultCount => (Piano != null && Piano.InFault ? 1 : 0) + (KeypadStatic ? 1 : 0) + (FlippedModule != "" ? 1 : 0);
    public int Signal => Mathf.Clamp(100 - 35 * FaultCount, 0, 100);

    // Keypad feedback lines start with this tag so the keypad can pick them out of the Feedback event.
    public const string KeypadTag = "🔢 ";
    private const double Level3PianoRecalibrationCooldownSeconds = 90.0;
    private const double Level3PianoRecalibrationChance = 0.20;

    // ---- State every peer can read (copied from the host) ----
    public string LevelId { get; private set; } = "";
    public bool IsTutorial => LevelId == "tutorial";
    public bool BlackoutSequenceActive { get; private set; }
    private int[] _prompterColorKeyMap = Array.Empty<int>(); // color index -> WASD index
    public int[] PrompterColorKeyMap => (int[])_prompterColorKeyMap.Clone();
    public event Action<bool> BlackoutSequenceChanged;
    public event Action PrompterColorMapChanged;
    private static readonly string[] PrompterColorNames = { "RED", "GREEN", "BLUE", "YELLOW" };
    private static readonly string[] PrompterColorHexes = { "#F44336", "#43A047", "#42A5F5", "#FDD835" };
    private static readonly string[] PrompterKeyNames = { "W", "A", "S", "D" };
    public static string PrompterColorName(int index) => PrompterColorNames[index];
    public static string PrompterColorHex(int index) => PrompterColorHexes[index];
    public static string PrompterKeyName(int index) => PrompterKeyNames[index];
    public TutorialStep CurrentStep { get; private set; } = TutorialStep.MeetStudio;
    public int QuotaMet { get; private set; }
    public int QuotaTarget { get; private set; } = 3;
    public string CallerName { get; private set; } = "";
    public Genre Topic { get; private set; } = Genre.Drama;
    public event Action TopicChanged;
    private static readonly Genre[] TutorialTopics = { Genre.Drama, Genre.Comedy, Genre.Music };
    public string CallerStory { get; private set; } = "";
    public int CallerNumber { get; private set; }
    public int CallerTotal { get; private set; }
    public int Strikes { get; private set; }
    public bool GameOver { get; private set; }
    public static int MaxStrikes => Instance?._broadcaster?.MaxStrikes ?? Instance?.CurrentLevel?.MaxStrikes ?? BroadcasterLogic.DefaultMaxStrikes;
    public event Action StrikesChanged;
    private int _session;          // changes whenever a level starts or ends, so old timers do nothing
    private bool _callerOnLine;

    // Same on every peer: the piano runs in lockstep and the keypad state is synced.

    private const string FirstLevelId = "morning_broadcast";
    private double _qualityTick, _sabotageTimer = -1;
    private double _qualityLow, _signalLow;
    // Line Override problem. The Operator UI shows ONLY KeypadLine (+ the static fault).
    // The Technician UI shows ONLY the level and the rule. Neither can solve it alone.
    public int KeypadLine { get; private set; }
    public int KeypadLevel { get; private set; }
    public bool KeypadStatic { get; private set; }
    public string RuleEvenSuffix { get; private set; } = "05";
    public string RuleOddSuffix { get; private set; } = "99";
    public bool HasKeypadProblem => KeypadLine > 0;
    public int AirtimeQuality { get; private set; } = 100;
    public event Action AirtimeChanged;
    public StudioPianoModule Piano { get; private set; }
    public SoundboardModule Soundboard { get; private set; }
    private static readonly string[] PianoSequences = { "Morning Jingle", "Night Jingle", "Breaking News Alert" };
    private int[] _pianoColorMap = Array.Empty<int>();   // key position -> color index
    public bool HasPianoColorMap => _pianoColorMap.Length > 0;
    public event Action PianoColorMapChanged;
    private const int PianoNotesPerJingle = 5;

    public int PianoColorOf(string letter)
    {
        int i = PianoColorCode.Keys().IndexOf(letter);
        return i >= 0 && i < _pianoColorMap.Length ? _pianoColorMap[i] : -1;
    }

    public string PianoKeyFor(int color)
    {
        var keys = PianoColorCode.Keys();
        for (int i = 0; i < _pianoColorMap.Length && i < keys.Count; i++)
            if (_pianoColorMap[i] == color) return keys[i];
        return "";
    }

    // Plain C# events. Subscribers MUST unsubscribe in _ExitTree.
    public event Action<TutorialStep> StepChanged;
    public event Action<string, bool> Feedback;
    public event Action CallerChanged;
    public event Action QuotaChanged;
    public event Action KeypadChanged;

    // ---- Host-only objects ----
    private TutorialLogic _tutorial;
    private BroadcasterLogic _broadcaster;
    private readonly List<Caller> _callers = new();
    private int _callerIndex;
    private Random _rng;
    private CallerBank _callerBank;
    private LineOverrideSession _override;
    public string PendingLevelId { get; set; } = "";
    public LevelDefinition CurrentLevel { get; private set; }   // null during the tutorial
    public event Action LevelStarted;
    private readonly HashSet<long> _endingDone = new();
    public override void _EnterTree() => Instance = this;

    private const ulong ModuleStrikeCooldownMs = 1200;   // wrong presses closer together than this give ONE strike. 0 = every wrong press is a strike.
    private ulong _lastModuleStrikeMs;
    private ulong _lastLevel3PianoRecalibrationMs;
    public int StolenPos { get; private set; } = -1;   // 1-based position in the Broadcaster's line, -1 = none
    public string StolenKey { get; private set; } = "";
    public event Action StolenKeyChanged;
    public void ReportStolenKey(int pos, string key) => RpcId(1, MethodName.ReportStolenKeyRpc, pos, key);

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void ReportStolenKeyRpc(int pos, string key)
    {
        if (!Multiplayer.IsServer()) return;
        Rpc(MethodName.SyncStolenKeyRpc, pos, key);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SyncStolenKeyRpc(int pos, string key)
    {
        StolenPos = pos; StolenKey = key;
        Fire(StolenKeyChanged);
    }
    private ulong _levelStartMs;

    // Seconds of the shift actually played. Stays 0 while the title card covers the screen.
    private double ShiftElapsed => Math.Max(0.0, ((long)Time.GetTicksMsec() - (long)_levelStartMs) / 1000.0);

    public bool ShiftTimeUp =>
        CurrentLevel != null && ShiftElapsed >= CurrentLevel.ShiftSeconds;
    private bool LevelHas(TaskKind k) => k switch
    {
        TaskKind.Keypad => CurrentLevel.HasKeypad,
        TaskKind.Piano => CurrentLevel.HasPiano,
        TaskKind.Soundboard => CurrentLevel.HasSoundboard,
        TaskKind.Memory => CurrentLevel.HasMemory,
        _ => false
    };

    private void SetLiveMask(int mask)   // host
    {
        _liveMask = mask;
        Rpc(MethodName.SyncLiveModulesRpc, mask);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SyncLiveModulesRpc(int mask)
    {
        _liveMask = mask;
        Fire(TasksChanged);   // the Operator's slot buttons refresh from this
    }

    private void ScheduleModuleSpawn(double delay = -1)
    {
        var d = CurrentLevel;
        _spawnTimer = delay > 0 ? delay : d.ModuleSpawnGap * (0.6 + _rng.NextDouble() * 0.8);
    }

    private void UpdateModuleSpawns(double delta)   // host, every frame
    {
        var d = CurrentLevel;

        // finished modules stop being live
        int mask = _liveMask;
        foreach (var k in ModuleKinds) if (IsDone(k)) mask &= ~(1 << (int)k);
        if (mask != _liveMask) SetLiveMask(mask);

        // nothing live? don't leave the Operator waiting long
        if (LiveCount() == 0 && _spawnTimer > d.ModuleIdleGap) _spawnTimer = d.ModuleIdleGap;

        _spawnTimer -= delta;
        if (_spawnTimer > 0) return;
        ScheduleModuleSpawn();

        int live = LiveCount();
        if (live >= d.MaxSimultaneousModules) return;
        if (live > 0 && _rng.NextDouble() > d.SimultaneousChance) return;   // overlap is a gamble

        var pool = new List<TaskKind>();
        foreach (var k in ModuleKinds)
            if (LevelHas(k) && TaskOf(k) is { Done: false } && !IsModuleLive(k)) pool.Add(k);
        if (pool.Count == 0) return;

        var pick = pool[_rng.Next(pool.Count)];
        SetLiveMask(_liveMask | (1 << (int)pick));
        StartModule(pick);
    }

    private void StartModule(TaskKind k)
    {
        switch (k)
        {
            case TaskKind.Keypad:
                if (_override == null) { GD.PushWarning("Keypad went live but _override is null, so no line was sent"); break; }
                SendKeypadProblem(0);
                GD.Print($"[Spawn] keypad line = {_override.Problem?.Line}");
                break;
            case TaskKind.Piano: StartRandomPiano(); break;
            case TaskKind.Soundboard: StartRandomSoundboard(); break;
            case TaskKind.Memory: break;   // starts when the Operator opens it
        }
        Say($"The {k} module needs attention!");
    }

    public string ClockText()
    {
        var d = CurrentLevel;
        if (d == null) return "8:00 AM";   // tutorial: fixed time

        double t = Math.Clamp(ShiftElapsed / d.ShiftSeconds, 0.0, 1.0);
        int minutes = (int)(d.ClockStartMinute + t * (d.ClockEndMinute - d.ClockStartMinute));
        int h24 = (minutes / 60) % 24, m = minutes % 60;
        int h12 = h24 % 12 == 0 ? 12 : h24 % 12;
        return $"{h12}:{m:00} {(h24 >= 12 ? "PM" : "AM")}";
    }

    public override void _Ready()
    {
        Piano = new StudioPianoModule();
        AddChild(Piano);
        Piano.Completed += OnPianoCompleted;
        Piano.KeyResult += OnPianoKey;

        Soundboard = new SoundboardModule();
        AddChild(Soundboard);
        Soundboard.Completed += OnSoundboardCompleted;

        CallDeferred(MethodName.HookNetwork);
    }

    public override void _ExitTree()
    {
        if (Piano != null) Piano.Completed -= OnPianoCompleted;
        if (Piano != null) Piano.KeyResult -= OnPianoKey;
        if (Soundboard != null) Soundboard.Completed -= OnSoundboardCompleted;
    }

    // ---------- Level locking ----------
    // TURN LOCKING ON/OFF HERE.
    //   true  = a level only opens after the level before it was finished with an A or S rank
    //   false = every level is open (handy for testing)
    public static bool LevelLockingEnabled = true;

    // In-memory progress for this game session only (resets every time the game is closed)
    private readonly HashSet<string> _clearedLevels = new();   // levels finished with an A or S
    public event Action ProgressChanged;

    public bool IsLevelCleared(string levelId) => _clearedLevels.Contains(levelId);

    // Wipes in-memory progress (every locked level locks again).
    public void ResetProgress()
    {
        _clearedLevels.Clear();
        ProgressChanged?.Invoke();
        SyncProgressToAll();
    }

    // Unlocks all levels for playtesting (triggered by secret developer keybind Ctrl + Shift + R)
    public void UnlockAllLevels()
    {
        _clearedLevels.Add("tutorial");
        _clearedLevels.Add("morning_broadcast");
        _clearedLevels.Add("afternoon_broadcast");
        _clearedLevels.Add("emergency_broadcast");
        ProgressChanged?.Invoke();
        SyncProgressToAll();
    }

    private void SyncProgressToAll()
    {
        if (Multiplayer.HasMultiplayerPeer() && Multiplayer.IsServer())
        {
            var arr = new string[_clearedLevels.Count];
            _clearedLevels.CopyTo(arr);
            Rpc(MethodName.SyncProgressRpc, arr);
        }
    }

    public override void _Input(InputEvent @event)
    {
        if (@event is not InputEventKey keyEvent || !keyEvent.Pressed || keyEvent.Echo)
            return;
        if (!keyEvent.CtrlPressed || !keyEvent.ShiftPressed)
            return;

        if (keyEvent.Keycode == Key.R)
        {
            GetViewport().SetInputAsHandled();
            UnlockAllLevels();
            Sfx.Play(this, "ping", 0f);
            GD.Print("[Dev] Ctrl+Shift+R pressed: All levels unlocked for testing!");
            return;
        }

        if (keyEvent.PhysicalKeycode is Key.Key1 or Key.Kp1)
        {
            GetViewport().SetInputAsHandled();
            if (!CanUseShiftFinishShortcuts()) return;
            FinishLevelPerfectly();
            GD.Print("[Dev] Ctrl+Shift+1 pressed: Perfect score.");
            return;
        }

        if (keyEvent.PhysicalKeycode is Key.Key2 or Key.Kp2)
        {
            GetViewport().SetInputAsHandled();
            if (!CanUseShiftFinishShortcuts()) return;
            FinishLevel();
            GD.Print("[Dev] Ctrl+Shift+2 pressed: Finished with current progress.");
        }
    }

    private bool CanUseShiftFinishShortcuts()
    {
        bool isHost = !Multiplayer.HasMultiplayerPeer() || Multiplayer.IsServer();
        return isHost && CurrentLevel != null && !IsTutorial && !Ended && Tasks.Count > 0;
    }

    private void FinishLevelPerfectly()
    {
        if (!CanUseShiftFinishShortcuts()) return;

        foreach (var task in Tasks)
        {
            task.Mistakes = 0;
            task.Failed = false;
            if (!task.IsHealth)
            {
                task.Done = true;
                task.Progress = task.Target;
            }
        }

        Rpc(MethodName.SyncStrikesRpc, 0);
        SyncTasks();
        int total = Tasks.Count;
        Rpc(MethodName.LevelCompleteRpc, 25, 25, total, total);
    }

    // Runs on every peer when a level is finished. Only A and S unlock the next level.
    private void RecordLevelResult(int score)
    {
        string rank = Rating(score).Rank;
        if (rank != "S" && rank != "A") return;
        if (string.IsNullOrEmpty(LevelId) || !_clearedLevels.Add(LevelId)) return;
        ProgressChanged?.Invoke();
        SyncProgressToAll();
    }

    // The host calls this for a player who just joined, so their lobby shows the same locks.
    public void SendProgressTo(long peerId)
    {
        if (!Multiplayer.IsServer()) return;
        var arr = new string[_clearedLevels.Count];
        _clearedLevels.CopyTo(arr);
        RpcId(peerId, MethodName.SyncProgressRpc, arr);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = false, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SyncProgressRpc(string[] cleared)
    {
        _clearedLevels.Clear();
        foreach (string id in cleared) _clearedLevels.Add(id);
        ProgressChanged?.Invoke();
    }

    // ---------- Pause (shared by everyone) ----------
    // Anyone can pause or resume. The host tells every peer, and each peer pauses its own scene tree.
    public bool IsPaused { get; private set; }
    public string PausedBy { get; private set; } = "";
    public event Action PauseChanged;
    private ulong _pauseStartMs;

    public void RequestPause(bool pause)
    {
        if (pause == IsPaused) return;
        if (pause && (string.IsNullOrEmpty(LevelId) || Ended)) return;   // nothing to pause

        if (!Multiplayer.HasMultiplayerPeer()) { ApplyPause(pause, "You"); return; }
        RpcId(1, MethodName.PauseRequestRpc, pause);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void PauseRequestRpc(bool pause)
    {
        if (!Multiplayer.IsServer() || pause == IsPaused) return;
        if (pause && (string.IsNullOrEmpty(LevelId) || Ended)) return;

        string who = "A player";
        var net = GetNodeOrNull<NetworkManager>("/root/NetworkManager");
        if (net != null && net.Players.TryGetValue(SenderId(), out var n) && !string.IsNullOrEmpty(n)) who = n;

        Rpc(MethodName.SetPausedRpc, pause, pause ? who : "");
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SetPausedRpc(bool paused, string by) => ApplyPause(paused, by);

    private void ApplyPause(bool paused, string by)
    {
        if (paused == IsPaused) return;
        IsPaused = paused;
        PausedBy = paused ? by : "";

        if (paused) _pauseStartMs = Time.GetTicksMsec();
        else
        {
            // the shift clock runs on real time, so push it forward by however long we were paused
            ulong gap = Time.GetTicksMsec() - _pauseStartMs;
            _levelStartMs += gap;
            if (_lastModuleStrikeMs != 0) _lastModuleStrikeMs += gap;
            if (_lastLevel3PianoRecalibrationMs != 0) _lastLevel3PianoRecalibrationMs += gap;
        }

        GetTree().Paused = paused;
        Fire(PauseChanged);
    }

    // Drops the pause without telling anyone: a level restarted or ended, or the room closed.
    private void ClearPause()
    {
        if (!IsPaused) return;
        IsPaused = false;
        PausedBy = "";
        GetTree().Paused = false;
        Fire(PauseChanged);
    }

    private void HookNetwork()
    {
        var net = GetNodeOrNull<NetworkManager>("/root/NetworkManager");
        if (net != null) net.RoomTerminated += _ => ClearPause();   // never leave the lobby frozen

        // Someone leaves in the middle of a game.
        Multiplayer.PeerDisconnected += OnPeerLeft;           // runs on the host (and on clients, for the other peers)
        Multiplayer.ServerDisconnected += OnHostLeft;         // runs on a client when the host is gone
    }

    // ---------- A player leaves mid-game ----------
    // A disconnect during an active level ends the shared game for everyone who remains.
    private Dictionary<long, string> _nameSnapshot = new();

    private void SnapshotNames()
    {
        var net = GetNodeOrNull<NetworkManager>("/root/NetworkManager");
        _nameSnapshot = net != null ? new Dictionary<long, string>(net.Players) : new();
    }

    // The host detects a client disconnect and announces one shared game-over screen.
    private void OnPeerLeft(long id)
    {
        if (!Multiplayer.HasMultiplayerPeer() || !Multiplayer.IsServer()) return;
        if (string.IsNullOrEmpty(LevelId) || Ended) return;

        string who = _nameSnapshot.TryGetValue(id, out var name) && !string.IsNullOrWhiteSpace(name)
            ? name
            : "A player";
        Rpc(MethodName.PlayerLeftGameOverRpc, who);
    }

    // The server has disappeared, so each remaining client returns locally to the lobby.
    private void OnHostLeft()
    {
        bool wasInGame = !string.IsNullOrEmpty(LevelId);
        var net = GetNodeOrNull<NetworkManager>("/root/NetworkManager");
        if (net != null)
            net.DisconnectReason = "The host has left. You have been returned to the lobby.";

        ResetSession();
        if (wasInGame)
            CallDeferred(MethodName.ReturnToLobbyAfterHostLeft);
    }

    private void ReturnToLobbyAfterHostLeft()
    {
        GetTree().ChangeSceneToFile("res://scenes/lobby.tscn");
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void PlayerLeftGameOverRpc(string playerName)
    {
        if (string.IsNullOrEmpty(LevelId) || Ended) return;

        ClearPause();
        GameOver = true;
        Sfx.Stop(this, "phone_sfx");
        Piano.SetActive(false);
        _endScreen = new GameOverScreen
        {
            ReasonOverride = $"{playerName} LEFT THE GAME.",
            SubtitleOverride = "The shift cannot continue without all three players.",
            AllowRestart = false,
            ShowStrikeMarks = false,
        };
        GetTree().Root.AddChild(_endScreen);
    }

    // ---------- Level title card ----------
    // Edit the names here. Any level not listed falls back to its id.
    private static readonly Dictionary<string, string> LevelTitles = new()
    {
        ["tutorial"] = "TUTORIAL",
        ["morning_broadcast"] = "01: MORNING BROADCAST",
        ["afternoon_broadcast"] = "02: AFTERNOON BROADCAST",
        ["emergency_broadcast"] = "03: EMERGENCY BROADCAST!",
    };
    private const float LevelIntroHold = 1.4f;                  // seconds the title stays after it fades in
    private const float LevelIntroDelay = 0.3f;                  // wait for the new scene to finish loading before the static starts
    private const float LevelIntroTotal = LevelIntroDelay + 0.8f + LevelIntroHold + 0.6f;   // wait + fade in + hold + fade out
    private float _introSeconds;                                 // how long the card covers the start of this level

    // Shows the title card for a level that is starting. Returns how long it covers the screen.
    // Does nothing (returns 0) if another title card is already up, like the tutorial -> Level 1 one.
    private float ShowLevelTitleCard(string levelId)
    {
        var tree = GetTree();
        if (tree == null || tree.GetNodesInGroup("level_title_card").Count > 0) return 0f;

        string title = LevelTitles.TryGetValue(levelId, out var name) ? name : levelId.Replace('_', ' ').ToUpperInvariant();
        var card = new LevelTitleCard
        {
            Title = title,
            Delay = LevelIntroDelay,
            Hold = LevelIntroHold,
            StartCovered = true,        // hides the scene swap underneath
            Dramatic = levelId == "emergency_broadcast",   // static + glitch letters: Level 3 only
            FadeOutWhenDone = true,
        };
        tree.Root.CallDeferred(Node.MethodName.AddChild, card);   // on the root so it survives the scene change
        return LevelIntroTotal;
    }

    // Called on EVERY peer from PlayerList.StartGameRpc.
    public void BeginLevel(string levelId)
    {
        LevelId = levelId;
        SnapshotNames();
        ClearPause();
        _introSeconds = ShowLevelTitleCard(levelId);
        _prompterColorKeyMap = Array.Empty<int>();
        PrompterColorMapChanged?.Invoke();
        _pianoColorMap = Array.Empty<int>(); Fire(PianoColorMapChanged);

        if (BlackoutSequenceActive)
        {
            BlackoutSequenceActive = false;
            BlackoutSequenceChanged?.Invoke(false);
        }
        CurrentLevel = LevelRegistry.Get(levelId);
        CurrentStep = TutorialStep.MeetStudio;
        QuotaMet = 0; QuotaTarget = CurrentLevel?.QuotaTarget ?? 3;
        TasksExpanded = true;
        CallerName = ""; CallerStory = ""; CallerNumber = 0; CallerTotal = 0;
        KeypadLine = 0; KeypadLevel = 0; KeypadStatic = false;
        StolenPos = -1; StolenKey = "";
        RuleEvenSuffix = "05"; RuleOddSuffix = "99";
        _tutorial = null; _broadcaster = null; _callers.Clear(); _override = null;
        AirtimeQuality = 100;
        _liveMask = 0; _spawnTimer = -1;
        Strikes = 0; GameOver = false; _qualityTick = 0; _sabotageTimer = -1;
        LevelFinished = false; FlippedModule = ""; BuildTasks();
        Topic = Genre.Drama;
        _qualityLow = 0; _signalLow = 0;
        _lastModuleStrikeMs = 0;
        _lastLevel3PianoRecalibrationMs = 0;
        _levelStartMs = Time.GetTicksMsec() + (ulong)(_introSeconds * 1000f);   // the shift clock starts when the card clears


        Piano.SetActive(false);
        Piano.Reset();
        Soundboard?.SetActive(false);
        Soundboard?.Reset();

        _session++; _callerOnLine = false;

        int revealSession = _session;
        GetTree().CreateTimer(CurrentLevel?.TaskRevealSeconds ?? 10, false).Timeout += () =>
        {
            if (revealSession != _session) return;   // a different level started
            TasksExpanded = false;                   // collapse to the main task
            Fire(TasksChanged);
        };

        if (!Multiplayer.IsServer()) return;
        if (!IsTutorial)
        {
            if (CurrentLevel != null) SetupRealLevel(CurrentLevel);
            return;
        }

        int players = GetNode<NetworkManager>("/root/NetworkManager").Players.Count;
        _tutorial = new TutorialLogic(players);
        _tutorial.StepChanged += OnHostStepChanged;

        _broadcaster = new BroadcasterLogic { PenaltiesEnabled = false };
        // Every run picks a different topic.
        _rng = new Random();
        Genre topic = TutorialTopics[_rng.Next(TutorialTopics.Length)];
        _broadcaster.SetQuota(topic, 3);
        SetTopic(topic);

        _callerBank = new CallerBank(_rng);
        _callers.Add(_callerBank.Legit(topic));    // caller 1: ACCEPT
        _callers.Add(_callerBank.Legit(topic));    // caller 2: ACCEPT
        _callers.Add(_callerBank.Raccoon(topic));  // caller 3: REJECT

        // Tutorial keeps the manual's printed rule (05 / 99) and no static faults.
        // A real shift should use LineOverrideRule.NewRandom(_rng) and allowStatic: true.
        _override = new LineOverrideSession(_rng, LineOverrideRule.Default(), allowStatic: false);
    }

    // Host only. Level coders fill this in: callers, quota, keypad for their level.
    private void SetupRealLevel(LevelDefinition def)
    {
        _rng = new Random();
        if (LevelId == "emergency_broadcast")
        {
            int[] colorToKey = { 0, 1, 2, 3 };
            for (int i = colorToKey.Length - 1; i > 0; i--)
            {
                int j = _rng.Next(i + 1);
                (colorToKey[i], colorToKey[j]) = (colorToKey[j], colorToKey[i]);
            }
            Rpc(MethodName.SyncPrompterColorMapRpc, colorToKey);
        }
        _callerBank = new CallerBank(_rng);
        _callerIndex = 0;

        Genre topic = def.Genres[_rng.Next(def.Genres.Count)];
        SetTopic(topic);

        _broadcaster = new BroadcasterLogic { PenaltiesEnabled = true, MaxStrikes = def.MaxStrikes };
        _broadcaster.SetQuota(topic, def.QuotaTarget);
        ScheduleSabotage();

        if (def.BuildCallers != null) _callers.AddRange(def.BuildCallers(_callerBank, topic));
        if (def.HasKeypad)
            _override = new LineOverrideSession(_rng, LineOverrideRule.NewRandom(_rng, def.KeypadRule), def.AllowStatic, def.KeypadMinLine, def.KeypadMaxLine);

        SetLiveMask(0);
        ScheduleModuleSpawn(def.FirstModuleDelay + _introSeconds);
        if (_callers.Count > 0) ScheduleNextCaller(0, 5.0 + _introSeconds);
    }

    // ---------- Requests (any peer -> host) ----------
    public void Report(TutorialAction action) => RpcId(1, MethodName.ReportRpc, (int)action);
    public void Decide(bool accept) => RpcId(1, MethodName.DecideRpc, accept);
    public void SubmitKeypad(string entry) => RpcId(1, MethodName.KeypadRpc, entry);
    public void ReportBlackoutSequence(bool active) => RpcId(1, MethodName.ReportBlackoutSequenceRpc, active);

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void ReportBlackoutSequenceRpc(bool active)
    {
        if (!Multiplayer.IsServer() || LevelId != "emergency_broadcast" || BlackoutSequenceActive == active) return;
        Rpc(MethodName.SyncBlackoutSequenceRpc, active);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void ReportRpc(int action)
    {
        if (!Multiplayer.IsServer() || _tutorial == null) return;
        Resolve((TutorialAction)action);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void DecideRpc(bool accept)
    {
        if (!Multiplayer.IsServer()) return;
        if (_tutorial == null) { RealDecide(accept); return; }   // real levels (teammates fill this in)

        TutorialStep step = _tutorial.Step;
        // only the two caller steps take decisions; ignore stray clicks at any other time
        if (step != TutorialStep.PracticeCaller && step != TutorialStep.SuspiciousCaller) return;

        // 1. judge the caller who is on the line right now, BEFORE anything changes
        Caller caller = _callers[_callerIndex];
        bool correct = accept ? _broadcaster.Accept(caller) : _broadcaster.Reject(caller);

        // 2. wrong answer: explain, no penalty, and the step does NOT advance
        if (!correct)
        {
            if (step == TutorialStep.SuspiciousCaller)
                Say("↻ Something is fishy about this caller. Read the story again. No penalty.");
            else
                Say("↻ Not this time. Does the story fit the topic? Try again. No penalty.");
            return;
        }

        // 3. right answer: the quota is synced AFTER Accept() has counted it
        if (accept) Rpc(MethodName.SyncQuotaRpc, _broadcaster.QuotaMet, _broadcaster.QuotaTarget);

        // 4. practice has two callers to accept: bring in the second one before the step completes
        if (step == TutorialStep.PracticeCaller && _callerIndex < 1)
        {
            SendCaller(_callerIndex + 1);
            return;
        }

        // 5. done: the caller hangs up (the phone bubble and ring go away on every screen), then move the tutorial forward exactly once
        _callerOnLine = false;
        Rpc(MethodName.SyncCallerRpc, "", "", 0, _callers.Count);
        Resolve(step == TutorialStep.PracticeCaller ? TutorialAction.CallerDecided : TutorialAction.RaccoonRejected);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void KeypadRpc(string entry)
    {
        if (!Multiplayer.IsServer() || _override == null) return;
        if (_tutorial != null && _tutorial.Step != TutorialStep.KeypadModule) return;

        switch (_override.Submit(entry))
        {
            case KeypadResult.Correct:
                if (_tutorial != null) Resolve(TutorialAction.KeypadSolved);
                else OnKeypadRouted();
                break;
            case KeypadResult.StaticCleared:
                Rpc(MethodName.SyncKeypadRpc, _override.Problem.Line, _override.Problem.Level,
                    _override.Rule.EvenSuffix, _override.Rule.OddSuffix, false);
                Say(KeypadTag + "Static cleared. Now enter the override code.", true);
                break;
            case KeypadResult.StaticBlocked:
                Say(KeypadTag + "⚡ Static on the line. Ask the Technician how to clear it.");
                break;
            default:
                if (_tutorial != null) Say(KeypadTag + "Wrong code. Read the line number to the Technician and try again. No penalty.");
                else ModuleStrike(TaskKind.Keypad, KeypadTag + "Wrong code. That's a strike.");
                break;
        }
    }
    private static void Fire(Action a)
    {
        if (a == null) return;
        foreach (Action h in a.GetInvocationList())
        {
            try { h(); }
            catch (Exception e) { GD.PushError($"[GameSession] subscriber {h.Target?.GetType().Name}.{h.Method.Name} failed: {e}"); }
        }
    }

    private static void Fire<T>(Action<T> a, T arg)
    {
        if (a == null) return;
        foreach (Action<T> h in a.GetInvocationList())
        {
            try { h(arg); }
            catch (Exception e) { GD.PushError($"[GameSession] subscriber {h.Target?.GetType().Name}.{h.Method.Name} failed: {e}"); }
        }
    }

    public void ApplyUiTint(Node root)
    {
        if (root == null) return;

        string phase = CurrentLevel?.BackgroundId;
        if (string.IsNullOrEmpty(phase)) phase = IsTutorial ? "morning" : "";

        // How strong the morning/afternoon tint is. 1 = the old look, 0 = no tint at all.
        const float DayTintStrength = 0.5f;

        Color tint = phase switch
        {
            "morning" => Colors.White.Lerp(new Color(1f, 0.84f, 0.66f), DayTintStrength),
            "afternoon" => Colors.White.Lerp(new Color(1f, 0.90f, 0.72f), DayTintStrength),
            "night" => new Color(0.68f, 0.78f, 1f),
            _ => Colors.White
        };

        ApplyUiTintToChildren(root, tint);
    }

    private static void ApplyUiTintToChildren(Node parent, Color tint)
    {
        parent.ChildEnteredTree += child => ApplyUiTintToNode(child, tint);

        foreach (Node child in parent.GetChildren())
        {
            ApplyUiTintToNode(child, tint);
        }
    }

    private static void ApplyUiTintToNode(Node node, Color tint)
    {
        if (node.Name.ToString() == "Background") return;

        if (node is CanvasItem item)
        {
            item.Modulate *= tint;
            return;
        }

        ApplyUiTintToChildren(node, tint);
    }

    // Swaps a scene's background for this level's version.
    // No level (tutorial) or no matching file = the scene keeps the background it already has.
    public void ApplyBackground(TextureRect rect, string role)
    {
        if (rect == null) { GD.PushWarning($"ApplyBackground({role}): %Background not found."); return; }

        // The tutorial has no level definition, so it uses the morning art
        string id = CurrentLevel?.BackgroundId;
        if (string.IsNullOrEmpty(id)) id = IsTutorial ? "morning" : "";
        if (id == "") return;

        foreach (string ext in new[] { "png", "jpg", "webp" })
        {
            string path = $"res://assets/images/{role}_{id}.{ext}";
            if (ResourceLoader.Exists(path))
            {
                rect.Texture = GD.Load<Texture2D>(path);
                return;
            }
        }
        GD.PushWarning($"ApplyBackground({role}): no file for '{id}' in res://assets/images/");
    }

    private void RealDecide(bool accept)
    {
        if (Ended || !_callerOnLine || _broadcaster == null || _callers.Count == 0) return;
        _callerOnLine = false;

        Caller caller = _callers[_callerIndex];
        int strikesBefore = _broadcaster.Strikes;
        bool correct = accept ? _broadcaster.Accept(caller) : _broadcaster.Reject(caller);

        var callersTask = TaskOf(TaskKind.Callers);
        if (accept && correct) Rpc(MethodName.SyncQuotaRpc, _broadcaster.QuotaMet, _broadcaster.QuotaTarget);
        if (!correct && callersTask != null) callersTask.Mistakes++;
        if (callersTask != null && _broadcaster.QuotaMet >= callersTask.Target) callersTask.Done = true;
        if (_broadcaster.Strikes != strikesBefore) Rpc(MethodName.SyncStrikesRpc, _broadcaster.Strikes);
        if (!correct) Say("Wrong call. That's a strike.");

        if (_broadcaster.Strikes >= _broadcaster.MaxStrikes) { Rpc(MethodName.GameOverRpc); return; }
        if (accept && caller.IsRaccoon) TriggerSabotage(true);

        SyncTasks();
        Rpc(MethodName.SyncCallerRpc, "", "", 0, _callers.Count);   // line goes quiet

        if (callersTask?.Done == true) { Say("Quota reached!", true); CheckLevelDone(); return; }
        if (_callerIndex + 1 < _callers.Count)
            ScheduleNextCaller(_callerIndex + 1, (CurrentLevel?.CallerGap ?? 6) * (0.75 + _rng.NextDouble() * 0.5));
        else
            FinishLevel();   // out of callers
    }

    private void ScheduleNextCaller(int index, double delay)
    {
        int session = _session;
        GetTree().CreateTimer(delay, false).Timeout += () =>
        {
            // do nothing if the level ended or restarted while we waited
            if (session != _session || GameOver || _broadcaster == null || index >= _callers.Count) return;
            SendCaller(index);
        };
    }

    public const double CallerTimeoutSeconds = 60.0;

    private void StartCallerTimeout(int index)
    {
        if (_tutorial != null || CurrentLevel == null) return;   // the tutorial never times out
        int session = _session;
        // second argument false = the timer freezes while the game is paused
        GetTree().CreateTimer(CallerTimeoutSeconds, false).Timeout += () => MissCaller(index, session);
    }

    private void MissCaller(int index, int session)
    {
        if (session != _session || Ended || _broadcaster == null) return;
        if (!_callerOnLine || _callerIndex != index) return;   // already accepted or rejected
        _callerOnLine = false;

        var callersTask = TaskOf(TaskKind.Callers);
        if (callersTask != null) callersTask.Mistakes++;

        _broadcaster.ExternalStrike();
        Rpc(MethodName.SyncStrikesRpc, _broadcaster.Strikes);
        Say("📞 The caller hung up. A missed call is a strike.");
        if (_broadcaster.Strikes >= _broadcaster.MaxStrikes) { Rpc(MethodName.GameOverRpc); return; }

        SyncTasks();
        Rpc(MethodName.SyncCallerRpc, "", "", 0, _callers.Count);   // line goes quiet, ring stops

        if (_callerIndex + 1 < _callers.Count)
            ScheduleNextCaller(_callerIndex + 1, (CurrentLevel?.CallerGap ?? 6) * (0.75 + _rng.NextDouble() * 0.5));
        else
            FinishLevel();
    }

    // ---------- Host logic ----------
    private long SenderId()
    {
        long id = Multiplayer.GetRemoteSenderId();
        return id == 0 ? 1 : id;   // 0 means "called locally on the host"
    }

    private void Resolve(TutorialAction action)
    {
        bool advanced = _tutorial.Report(action, SenderId());
        if (!advanced && action == TutorialAction.Acknowledged)
            Say($"✔ {_tutorial.AckCount}/{_tutorial.PlayersNeeded} ready. Waiting for the others...", true);
    }

    private void OnHostStepChanged(TutorialStep step)
    {
        if (step == TutorialStep.KeypadModule) SendKeypadProblem();   // data first, then the step
        else if (step == TutorialStep.PianoModule) StartTutorialPiano();   // configure first, then the step
        Rpc(MethodName.SyncStepRpc, (int)step);
        if (step == TutorialStep.PracticeCaller) SendCaller(0);
        else if (step == TutorialStep.SuspiciousCaller) SendCaller(2);   // the raccoon is caller 3
    }

    private void SendKeypadProblem(double staticChance = 0.2)
    {
        var p = _override.NewProblem(null, staticChance);
        Rpc(MethodName.SyncKeypadRpc, p.Line, p.Level, _override.Rule.EvenSuffix, _override.Rule.OddSuffix, p.StaticFault);
    }

    private void SendCaller(int index)
    {
        _callerOnLine = true;
        _callerIndex = index;
        Caller c = _callers[index];
        Rpc(MethodName.SyncCallerRpc, c.Name, c.Story, index + 1, _callers.Count);
        StartCallerTimeout(index);
    }

    private void Say(string text, bool success = false) => Rpc(MethodName.FeedbackRpc, text, success);

    // ---------- Replies (host -> everyone, including the host itself) ----------
    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SyncStepRpc(int step)
    {
        GD.Print($"[GS peer {Multiplayer.GetUniqueId()}] id={GetInstanceId()} step={CurrentStep} stepSubscribers={StepSubs}");
        CurrentStep = (TutorialStep)step;

        // Tutorial finished: queue Level 1 on every peer (runs everywhere, so every machine knows it)
        if (IsTutorial && CurrentStep == TutorialStep.Done && string.IsNullOrEmpty(PendingLevelId))
            PendingLevelId = FirstLevelId;

        Fire(StepChanged, CurrentStep);
    }

    // Each peer calls this when its title card has finished showing.
    public void ReportEndingDone() => RpcId(1, MethodName.EndingDoneRpc);

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void EndingDoneRpc()
    {
        if (!Multiplayer.IsServer()) return;
        _endingDone.Add(SenderId());
        int players = GetNode<NetworkManager>("/root/NetworkManager").Players.Count;
        if (_endingDone.Count < players) return;
        _endingDone.Clear();
        Rpc(MethodName.StartPendingLevelRpc);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void StartPendingLevelRpc()
    {
        if (string.IsNullOrEmpty(PendingLevelId)) return;
        BeginLevel(PendingLevelId);          // IsTutorial is now false
        GetTree().ReloadCurrentScene();      // role screens restart in real-level mode
        LevelStarted?.Invoke();
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SyncCallerRpc(string name, string story, int number, int total)
    {
        GD.Print($"[GS peer {Multiplayer.GetUniqueId()}] caller='{name}' callerSubscribers={CallerChanged?.GetInvocationList().Length ?? 0}");
        CallerName = name; CallerStory = story; CallerNumber = number; CallerTotal = total;
        Fire(CallerChanged);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SyncKeypadRpc(int line, int level, string evenSuffix, string oddSuffix, bool staticFault)
    {
        KeypadLine = line; KeypadLevel = level; KeypadStatic = staticFault;
        RuleEvenSuffix = evenSuffix; RuleOddSuffix = oddSuffix;
        Fire(KeypadChanged);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SyncQuotaRpc(int met, int target)
    {
        QuotaMet = met; QuotaTarget = target;
        Fire(QuotaChanged);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void FeedbackRpc(string text, bool success) => Feedback?.Invoke(text, success);

    public void ReportAirtime(int delta) => RpcId(1, MethodName.ReportAirtimeRpc, delta);

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void ReportAirtimeRpc(int delta)
    {
        if (!Multiplayer.IsServer()) return;
        ApplyAirtime(delta);
    }

    private void ApplyAirtime(int delta)   // host only
    {
        if (delta > 0 && TaskOf(TaskKind.Quality)?.Failed == true) return;
        int q = Mathf.Clamp(AirtimeQuality + delta, 0, 100);
        if (q != AirtimeQuality) Rpc(MethodName.SyncAirtimeRpc, q);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SyncAirtimeRpc(int currentQuality)
    {
        AirtimeQuality = currentQuality;
        Fire(AirtimeChanged);
    }

    // ---------- Studio Piano (Module B) ----------
    // Requests (any peer -> host)
    public void PianoKey(string letter) => RpcId(1, MethodName.PianoKeyRpc, letter);
    public void PianoOctave(int direction) => RpcId(1, MethodName.PianoOctaveRpc, direction);

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void PianoKeyRpc(string letter)
    {
        if (!Multiplayer.IsServer()) return;
        Rpc(MethodName.PianoApplyKeyRpc, letter);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void PianoOctaveRpc(int direction)
    {
        if (!Multiplayer.IsServer()) return;
        Rpc(MethodName.PianoApplyOctaveRpc, direction);
    }

    // Host logic
    public void StartRandomPiano(bool showNotes = false, float timeLimit = 0f)
    {
        if (!Multiplayer.IsServer()) return;
        _rng ??= new Random();
        string name = PianoSequences[_rng.Next(PianoSequences.Length)];

        // fresh note order + fresh color code every time, so nothing can be memorized
        int total = new List<StudioPianoData.Cue>(StudioPianoData.GetJingles()[name]).Count;
        int[] order = new int[total];
        for (int i = 0; i < total; i++) order[i] = i;
        for (int i = total - 1; i > 0; i--) { int j = _rng.Next(i + 1); (order[i], order[j]) = (order[j], order[i]); }
        Array.Resize(ref order, Math.Min(total, PianoNotesPerJingle));

        // useOctave = false: the chain is now Broadcaster color -> Technician key -> Operator press
        Rpc(MethodName.PianoConfigureRpc, name, false, timeLimit, showNotes, order, PianoColorCode.NewMap(_rng));
    }
    // Tutorial only: one fixed jingle (Morning Jingle: C E G), no fault, no timer.
    // The Operator sees only the name, the Broadcaster reads the colors, the Technician maps color -> key.
    private void StartTutorialPiano()
    {
        if (!Multiplayer.IsServer()) return;
        _rng ??= new Random();
        int[] order = { 0, 1, 2 };
        Rpc(MethodName.PianoConfigureRpc, "Morning Jingle", false, 0f, false, order, PianoColorCode.NewMap(_rng));
    }

    // Call this from your sabotage logic when you want "keys flash red".
    public void TriggerPianoFault()
    {
        if (!Multiplayer.IsServer()) return;
        Rpc(MethodName.PianoFaultRpc);
    }

    private void OnPianoCompleted()
    {
        // Tutorial: the jingle being played finishes the step (no level, no strikes)
        if (Multiplayer.IsServer() && _tutorial != null)
        {
            if (_tutorial.Step != TutorialStep.PianoModule) return;
            Piano.SetActive(false);
            Say("🎹 Jingle played!", true);
            Resolve(TutorialAction.PianoPlayed);
            return;
        }
        if (!Multiplayer.IsServer() || CurrentLevel == null || Ended) return;

        var t = TaskOf(TaskKind.Piano);
        if (t != null)
        {
            t.Progress++;
            if (t.Progress >= t.Target)
            {
                t.Done = true;
                Piano.SetActive(false);
                if (FlippedModule == "Piano") Rpc(MethodName.SyncFlipRpc, "");
                Say("🎹 Piano finished!", true);
                SyncTasks(); CheckLevelDone();
                return;
            }
            SyncTasks();
        }
        Say("🎹 Jingle played!", true);
        StartRandomPiano();
    }

    private void SetTopic(Genre genre) => Rpc(MethodName.SyncTopicRpc, (int)genre);

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SyncPrompterColorMapRpc(int[] colorToKey)
    {
        _prompterColorKeyMap = colorToKey == null ? Array.Empty<int>() : (int[])colorToKey.Clone();
        PrompterColorMapChanged?.Invoke();
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SyncBlackoutSequenceRpc(bool active)
    {
        if (BlackoutSequenceActive == active) return;
        BlackoutSequenceActive = active;
        BlackoutSequenceChanged?.Invoke(active);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SyncTopicRpc(int genre)
    {
        Topic = (Genre)genre;
        Fire(TopicChanged);
    }

    // Replies (host -> everyone, including the host)
    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void PianoConfigureRpc(string sequence, bool useOctave, float timeLimit, bool showNotes, int[] order, int[] colorMap)
    {
        _pianoColorMap = colorMap == null ? Array.Empty<int>() : (int[])colorMap.Clone();

        var all = sequence == StudioPianoData.RecalibrationName
            ? new List<StudioPianoData.Cue>(StudioPianoData.GetRecalibration())
            : new List<StudioPianoData.Cue>(StudioPianoData.GetJingles()[sequence]);
        var cues = new List<StudioPianoData.Cue>();
        if (order == null || order.Length == 0) cues = all;
        else foreach (int i in order) if (i >= 0 && i < all.Count) cues.Add(all[i]);

        Fire(PianoColorMapChanged);   // before Start(), so the Technician's table is ready first
        Piano.Configure(sequence, cues, useOctave, timeLimit, showNotes);
        Piano.SetActive(true);
        Piano.Start();
    }
    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void PianoApplyKeyRpc(string letter) => Piano.RequestKey(letter);

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void PianoApplyOctaveRpc(int direction) => Piano.RequestOctaveStep(direction);

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void PianoFaultRpc() => Piano.TriggerFault();

    // Soundboard Host & RPCs
    public void StartRandomSoundboard(float timeLimit = 0f, bool showSequence = false)
    {
        if (!Multiplayer.IsServer()) return;
        _rng ??= new Random();
        string[] sequence = SoundboardData.RandomSequence(_rng);
        string[] padSoundMap = SoundboardData.RandomSoundMap(_rng);
        string[] pressMap = SoundboardData.RandomPressMap(_rng);
        Rpc(MethodName.SoundboardConfigureRpc, sequence, padSoundMap, pressMap, timeLimit, showSequence);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SoundboardConfigureRpc(string[] sequence, string[] padSoundMap, string[] pressMap, float timeLimit, bool showSequence)
    {
        Soundboard.Configure(sequence, padSoundMap, pressMap, timeLimit, showSequence);
        Soundboard.SetActive(true);
        Soundboard.Start();
    }

    public void SoundboardPad(string padId)
    {
        if (!Multiplayer.HasMultiplayerPeer()) { Soundboard.RequestPad(padId); return; }
        Rpc(MethodName.SoundboardApplyPadRpc, padId);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SoundboardApplyPadRpc(string padId) => Soundboard.RequestPad(padId);

    public void SoundboardReset()
    {
        if (!Multiplayer.HasMultiplayerPeer()) { Soundboard.ResetSequence(); return; }
        Rpc(MethodName.SoundboardApplyResetRpc);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SoundboardApplyResetRpc() => Soundboard.ResetSequence();

    private void OnSoundboardCompleted()
    {
        if (!Multiplayer.IsServer() || CurrentLevel == null || Ended) return;

        var t = TaskOf(TaskKind.Soundboard);
        if (t != null && !t.Done)
        {
            t.Progress++;
            if (t.Progress >= t.Target)
            {
                t.Done = true;
                Soundboard.SetActive(false);
                Say("📻 Soundboard finished!", true);
                SyncTasks(); CheckLevelDone();
                return;
            }
            SyncTasks();
        }
        Say("📻 Sound cue played!", true);
        StartRandomSoundboard();
    }

    // ---------- Memory (Module D) ----------
    public void MemoryStrike() => RpcId(1, MethodName.MemoryStrikeRpc);
    public void MemorySolved() => RpcId(1, MethodName.MemorySolvedRpc);

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void MemoryStrikeRpc()
    {
        if (!Multiplayer.IsServer() || CurrentLevel == null || Ended || IsDone(TaskKind.Memory)) return;
        ModuleStrike(TaskKind.Memory, "Wrong memory button. That's a strike.");
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void MemorySolvedRpc()
    {
        if (!Multiplayer.IsServer() || CurrentLevel == null || Ended) return;
        var t = TaskOf(TaskKind.Memory);
        if (t == null || t.Done) return;

        t.Progress++;
        if (t.Progress >= t.Target) t.Done = true;
        Say("Memory module solved!", true);
        SyncTasks();
        CheckLevelDone();
    }

    // ---------- Quality, sabotage, strikes (host) ----------
    public override void _Process(double delta)
    {
        if (CurrentLevel == null || IsTutorial || Ended || _broadcaster == null) return;
        if (!Multiplayer.HasMultiplayerPeer() || !Multiplayer.IsServer()) return;

        _qualityTick += delta;
        if (_qualityTick >= 1.0)
        {
            _qualityTick -= 1.0;
            int faults = FaultCount;
            ApplyAirtime(faults > 0 ? -CurrentLevel.FaultDrain * faults : CurrentLevel.CalmRecovery);
        }

        CheckHealthTasks(delta);
        UpdateModuleSpawns(delta);
        if (ShiftTimeUp) FinishLevel();   // shift over: score whatever was completed
        if (_sabotageTimer > 0)
        {
            _sabotageTimer -= delta;
            if (_sabotageTimer <= 0) { TriggerSabotage(); ScheduleSabotage(); }
        }
    }

    private void ScheduleSabotage()
    {
        double interval = CurrentLevel?.SabotageInterval ?? 0;
        _sabotageTimer = interval <= 0 ? -1 : interval * (0.7 + _rng.NextDouble() * 0.6);   // a little random
    }



    // fromCaller = true when accepting the raccoon caller set it off: that one gets no popup.
    public void TriggerSabotage(bool fromCaller = false)
    {
        if (!Multiplayer.IsServer() || Ended) return;

        var options = new List<Action>();
        bool pianoLive = CurrentLevel?.HasPiano == true && !IsDone(TaskKind.Piano) && IsModuleLive(TaskKind.Piano);
        bool keypadLive = _override?.Problem != null && !IsDone(TaskKind.Keypad) && IsModuleLive(TaskKind.Keypad);

        bool level3PianoCooldownReady = _lastLevel3PianoRecalibrationMs == 0
            || Time.GetTicksMsec() - _lastLevel3PianoRecalibrationMs >= Level3PianoRecalibrationCooldownSeconds * 1000;
        bool pianoCanFault = pianoLive && Piano.Active && !Piano.InFault
            && Piano.Status == StudioPianoModule.PianoStatus.Working;
        if (pianoCanFault && (LevelId != "emergency_broadcast"
            || (level3PianoCooldownReady && _rng.NextDouble() < Level3PianoRecalibrationChance)))
        {
            options.Add(() =>
            {
                if (LevelId == "emergency_broadcast")
                    _lastLevel3PianoRecalibrationMs = Time.GetTicksMsec();
                Say("🦝 The raccoon is chewing the piano wires! Keys flashing red.");
                TriggerPianoFault();
            });
        }

        if (keypadLive && !_override.Problem.StaticFault)
            options.Add(() =>
            {
                var p = _override.Problem;
                p.StaticFault = true;
                Rpc(MethodName.SyncKeypadRpc, p.Line, p.Level, _override.Rule.EvenSuffix, _override.Rule.OddSuffix, true);
                Say(KeypadTag + "⚡ The raccoon is on the line! Static. Ask the Technician how to clear it.");
            });

        if (CurrentLevel?.FlipSabotage == true && FlippedModule == "")
        {
            if (keypadLive) options.Add(() => FlipModule("Keypad"));
            if (pianoLive) options.Add(() => FlipModule("Piano"));
        }

        if (options.Count == 0) return;
        options[_rng.Next(options.Count)]();
        if (!fromCaller) AnnounceSabotage("Operator");   // piano, keypad and flips all hit the Operator's modules
    }

    // ---------- Sabotage popup (shown on every player's screen) ----------
    // Call this whenever a sabotage starts, from any role. Safe to call offline too.
    // role = whose screen got sabotaged ("Operator", "Broadcaster" or "Technician"); only that player sees the popup.
    public string LocalRole = "";   // each role screen sets this in _Ready

    public void AnnounceSabotage(string role)
    {
        if (Ended) return;
        if (!Multiplayer.HasMultiplayerPeer()) { ShowSabotagePopupRpc(role); return; }
        Rpc(MethodName.ShowSabotagePopupRpc, role);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void ShowSabotagePopupRpc(string role)
    {
        if (Ended || GameOver || role != LocalRole) return;
        SabotagePopup.Show(GetTree());
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SyncStrikesRpc(int strikes)
    {
        bool gotStrike = strikes > Strikes;
        Strikes = strikes;
        Fire(StrikesChanged);
        if (gotStrike) { Sfx.Play(this, "wrong_sfx", -6f); ShowStrikeFlash(); }   // every strike source ends up here
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void GameOverRpc()
    {
        ClearPause();
        GameOver = true;
        Sfx.Stop(this, "phone_sfx");   // silence the ringing phone
        Piano.SetActive(false);
        _endScreen = new GameOverScreen();
        GetTree().Root.AddChild(_endScreen);
    }

    public void RestartCurrentLevel()
    {
        if (string.IsNullOrEmpty(LevelId)) return;
        if (!Multiplayer.HasMultiplayerPeer())
        {
            RestartCurrentLevelRpc(LevelId);
            return;
        }

        RpcId(1, MethodName.RestartCurrentLevelRequestRpc);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void RestartCurrentLevelRequestRpc()
    {
        if (!Multiplayer.IsServer() || string.IsNullOrEmpty(LevelId)) return;
        Rpc(MethodName.RestartCurrentLevelRpc, LevelId);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void RestartCurrentLevelRpc(string levelId)
    {
        if (string.IsNullOrEmpty(levelId)) return;
        if (IsInstanceValid(_endScreen)) _endScreen.QueueFree();
        _endScreen = null;
        BeginLevel(levelId);
        GetTree().ReloadCurrentScene();
    }

    // ---------- Next level ----------
    // The order levels are played in. Edit this if you add a level.
    private static readonly string[] LevelOrder = { "morning_broadcast", "afternoon_broadcast", "emergency_broadcast" };

    public string NextLevelId
    {
        get
        {
            int i = Array.IndexOf(LevelOrder, LevelId);
            return i >= 0 && i + 1 < LevelOrder.Length ? LevelOrder[i + 1] : "";
        }
    }

    public bool HasNextLevel => NextLevelId != "";

    // With locking on, the next level only opens after this one was cleared with an A or S.
    public bool CanPlayNextLevel => HasNextLevel && (!LevelLockingEnabled || IsLevelCleared(LevelId));

    // For the result screen's NEXT LEVEL button. Anyone can press it, the host starts it for everyone.
    public void RequestNextLevel()
    {
        if (!CanPlayNextLevel) return;
        if (!Multiplayer.HasMultiplayerPeer()) { NextLevelRpc(NextLevelId); return; }
        RpcId(1, MethodName.NextLevelRequestRpc);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void NextLevelRequestRpc()
    {
        if (!Multiplayer.IsServer() || !CanPlayNextLevel) return;
        Rpc(MethodName.NextLevelRpc, NextLevelId);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void NextLevelRpc(string levelId)
    {
        if (string.IsNullOrEmpty(levelId)) return;
        if (IsInstanceValid(_endScreen)) _endScreen.QueueFree();
        _endScreen = null;
        BeginLevel(levelId);                 // shows the next level's title card too
        GetTree().ReloadCurrentScene();
    }

    // ---------- Back to the players list ----------
    // Anyone can ask. The host tells EVERYONE to go back together.
    public void ReturnToParty()
    {
        if (!Multiplayer.HasMultiplayerPeer()) { ResetSession(); GetTree().ChangeSceneToFile(PartyScenePath); return; }
        RpcId(1, MethodName.ReturnRequestRpc);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void ReturnRequestRpc()
    {
        if (!Multiplayer.IsServer()) return;
        Rpc(MethodName.ReturnToPartyRpc);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void ReturnToPartyRpc()
    {
        ResetSession();
        GetTree().ChangeSceneToFile(PartyScenePath);
    }

    // ---------- Finish duty: after the last level, roll the credits ----------
    // The result screen's FINISH DUTY button (last level only). Anyone can press it, everyone goes to the credits together.
    public const string CreditsScenePath = "res://scenes/credits.tscn";
    public bool IsFinalLevel => LevelId == LevelOrder[LevelOrder.Length - 1];
    // true while the credits were started by FINISH DUTY: leaving them then goes back to the players list, not the main menu
    public bool CreditsFromDuty { get; set; }

    public void FinishDuty()
    {
        if (!Multiplayer.HasMultiplayerPeer()) { FinishDutyRpc(); return; }
        RpcId(1, MethodName.FinishDutyRequestRpc);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void FinishDutyRequestRpc()
    {
        if (!Multiplayer.IsServer()) return;
        Rpc(MethodName.FinishDutyRpc);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void FinishDutyRpc()
    {
        ResetSession();
        CreditsFromDuty = true;
        GetTree().ChangeSceneToFile(CreditsScenePath);
    }

    private void ResetSession()
    {
        ClearPause();
        if (IsInstanceValid(_endScreen)) _endScreen.QueueFree();
        _endScreen = null;
        Tasks.Clear(); FlippedModule = ""; LevelFinished = false;

        CurrentLevel = null; LevelId = ""; GameOver = false;
        _prompterColorKeyMap = Array.Empty<int>();
        PrompterColorMapChanged?.Invoke();
        _pianoColorMap = Array.Empty<int>(); Fire(PianoColorMapChanged);

        BlackoutSequenceActive = false;
        BlackoutSequenceChanged?.Invoke(false);
        _tutorial = null; _broadcaster = null; _override = null; _callers.Clear(); _endingDone.Clear();
        Strikes = 0; AirtimeQuality = 100; Topic = Genre.Drama;
        _sabotageTimer = -1; _qualityTick = 0;
        StolenPos = -1; StolenKey = "";
        Piano.SetActive(false);
        Piano.Reset();
        Soundboard?.SetActive(false);
        Soundboard?.Reset();

        _session++; _callerOnLine = false;
    }

    // ---------- Tasks and score ----------
    public LevelTask TaskOf(TaskKind k) => Tasks.Find(t => t.Kind == k);
    public bool IsDone(TaskKind k) => TaskOf(k)?.Done == true;

    private void BuildTasks()
    {
        Tasks.Clear();
        var d = CurrentLevel;
        if (d == null) return;
        Tasks.Add(new LevelTask { Kind = TaskKind.Callers, Target = d.QuotaTarget });
        if (d.HasKeypad) Tasks.Add(new LevelTask { Kind = TaskKind.Keypad, Target = d.KeypadTarget });
        if (d.HasPiano) Tasks.Add(new LevelTask { Kind = TaskKind.Piano, Target = d.PianoTarget });
        if (d.HasSoundboard) Tasks.Add(new LevelTask { Kind = TaskKind.Soundboard, Target = d.SoundboardTarget });
        if (d.HasMemory) Tasks.Add(new LevelTask { Kind = TaskKind.Memory, Target = d.MemoryTarget });
        Tasks.Add(new LevelTask { Kind = TaskKind.Quality });
        Tasks.Add(new LevelTask { Kind = TaskKind.Signal });
    }

    public string TaskText(LevelTask t) => t.Kind switch
    {
        TaskKind.Callers => $"Accept {t.Target} {Topic} callers ({Math.Min(QuotaMet, t.Target)}/{t.Target})",
        TaskKind.Keypad => $"Route {t.Target} lines on the keypad ({t.Progress}/{t.Target})",
        TaskKind.Piano => $"Play {t.Target} jingles ({t.Progress}/{t.Target})",
        TaskKind.Soundboard => $"Play {t.Target} sound cues ({t.Progress}/{t.Target})",
        TaskKind.Memory => $"Solve {t.Target} memory puzzle{(t.Target == 1 ? "" : "s")} ({t.Progress}/{t.Target})",
        TaskKind.Quality => $"Keep Quality above {CurrentLevel?.QualityFloor}%",
        TaskKind.Signal => $"Keep Signal above {CurrentLevel?.SignalFloor}%",
        _ => t.Kind.ToString()   // safety net so a new TaskKind never crashes the game
    };
    // Per-player UI state (not networked): is the Task box showing the full list?
    public bool TasksExpanded { get; private set; } = true;

    public void ToggleTasks()
    {
        TasksExpanded = !TasksExpanded;
        Fire(TasksChanged);
    }

    // Makes the Task box clickable. Call once from each screen after the label is set up.
    public void HookTaskToggle(RichTextLabel label)
    {
        if (label == null) return;

        void OnGui(InputEvent e)
        {
            if (e is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left }) ToggleTasks();
        }

        label.MouseFilter = Control.MouseFilterEnum.Stop;
        label.MouseDefaultCursorShape = Control.CursorShape.PointingHand;
        label.GuiInput += OnGui;

        // also make the whole card clickable, not just the text
        Node n = label.GetParent();
        while (n != null && n.Name != "Task") n = n.GetParent();
        if (n is Control panel)
        {
            panel.MouseFilter = Control.MouseFilterEnum.Stop;
            panel.MouseDefaultCursorShape = Control.CursorShape.PointingHand;
            panel.GuiInput += OnGui;
        }
    }

    // The same text on every role's Task box.
    // Which tasks are "main" for each screen.
    private static bool BelongsTo(string role, TaskKind k) => role switch
    {
        "broadcaster" => k == TaskKind.Callers,
        "technician" => k == TaskKind.Quality || k == TaskKind.Signal,
        "operator" => k is TaskKind.Keypad or TaskKind.Piano or TaskKind.Soundboard or TaskKind.Memory,
        _ => true
    };

    public string TaskBbcode(string role = "")
    {
        bool full = TasksExpanded || CurrentLevel == null;
        var sb = new StringBuilder();
        foreach (var t in Tasks)
        {
            // collapsed: only this role's tasks, and finished ones drop off
            if (!full && (t.Done || !BelongsTo(role, t.Kind))) continue;

            string text = TaskText(t);
            if (t.Failed) sb.Append($"[color=#B3261E]- {text} (FAILED)[/color]\n");
            else if (t.Done) sb.Append($"[color=#7A7A7A][s]- {text}[/s][/color]\n");
            else sb.Append($"- {text}\n");
        }

        string body = sb.ToString().TrimEnd('\n');
        if (!full)
        {
            if (body == "") body = "[color=#7A7A7A]All done![/color]";
            body += "\n[color=#7A7A7A][i]click for all tasks[/i][/color]";
        }
        return body;
    }

    public static (string Rank, string Title) Rating(int score) =>
        score >= 40 ? ("S", "Perfect Broadcast") :
        score >= 31 ? ("A", "Golden Broadcast") :
        score >= 25 ? ("B", "Stable Broadcast") :
                      ("F", "Broadcast Failure");

    private void AddMistake(TaskKind k)
    {
        var t = TaskOf(k);
        if (t == null) return;
        t.Mistakes++;
        SyncTasks();
    }

    private void OnPianoKey(string letter, bool correct)
    {
        if (!Multiplayer.IsServer() || CurrentLevel == null || Ended || correct) return;
        if (!IsDone(TaskKind.Piano)) ModuleStrike(TaskKind.Piano, "Wrong piano key. That's a strike.");
    }

    // Host only: a wrong answer inside a module.
    private void ModuleStrike(TaskKind kind, string message)
    {
        if (!Multiplayer.IsServer() || CurrentLevel == null || _broadcaster == null || Ended) return;

        var task = TaskOf(kind);
        if (task != null) task.Mistakes++;   // always hurts that task's accuracy score
        SyncTasks();

        ulong now = Time.GetTicksMsec();
        if (_lastModuleStrikeMs != 0 && now - _lastModuleStrikeMs < ModuleStrikeCooldownMs) return;   // button mashing counts once
        _lastModuleStrikeMs = now;

        _broadcaster.ExternalStrike();
        Rpc(MethodName.SyncStrikesRpc, _broadcaster.Strikes);
        Say(message);
        if (_broadcaster.Strikes >= _broadcaster.MaxStrikes) Rpc(MethodName.GameOverRpc);
    }

    // Runs on every peer: the whole screen flashes red for about a second.
    private void ShowStrikeFlash()
    {
        var layer = new CanvasLayer { Layer = 90 };   // above gameplay, below the end screens
        GetTree().Root.AddChild(layer);

        var rect = new ColorRect { Color = new Color(0.9f, 0.1f, 0.1f, 0f), MouseFilter = Control.MouseFilterEnum.Ignore };
        layer.AddChild(rect);
        rect.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

        var tween = layer.CreateTween();
        tween.TweenProperty(rect, "color:a", 0.5f, 0.08);   // snap to red
        tween.TweenProperty(rect, "color:a", 0.0f, 0.92);   // fade out
        tween.TweenCallback(Callable.From(layer.QueueFree));
    }

    private void OnKeypadRouted()
    {
        var t = TaskOf(TaskKind.Keypad);
        if (t == null) { Say(KeypadTag + "Line routed!", true); SendKeypadProblem(); return; }

        t.Progress++;
        Say(KeypadTag + "Line routed!", true);
        if (t.Progress >= t.Target)
        {
            t.Done = true;
            Rpc(MethodName.SyncKeypadRpc, 0, 0, _override.Rule.EvenSuffix, _override.Rule.OddSuffix, false);   // line 0 = nothing incoming
            if (FlippedModule == "Keypad") Rpc(MethodName.SyncFlipRpc, "");
            Say(KeypadTag + "✔ All lines routed.", true);
        }
        else SendKeypadProblem();

        SyncTasks();
        CheckLevelDone();
    }

    private void CheckHealthTasks(double delta)
    {
        var d = CurrentLevel;
        bool changed = false;

        var q = TaskOf(TaskKind.Quality);
        if (q != null && !q.Failed)
        {
            _qualityLow = AirtimeQuality <= d.QualityFloor ? _qualityLow + delta : 0;   // resets when it recovers
            if (_qualityLow >= d.HealthGrace) { q.Failed = true; changed = true; }
        }

        var s = TaskOf(TaskKind.Signal);
        if (s != null && !s.Failed)
        {
            _signalLow = Signal <= d.SignalFloor ? _signalLow + delta : 0;
            if (_signalLow >= d.HealthGrace) { s.Failed = true; changed = true; }
        }

        if (changed) SyncTasks();
    }
    private void CheckLevelDone()
    {
        foreach (var t in Tasks)
            if (!t.IsHealth && !t.Done) return;
        FinishLevel();
    }

    private void FinishLevel()
    {
        if (!Multiplayer.IsServer() || Ended || Tasks.Count == 0) return;

        int total = Tasks.Count, completed = 0;
        double share = 25.0 / total, accuracy = 0;
        foreach (var t in Tasks)
        {
            bool ok = t.IsHealth ? !t.Failed : t.Done;
            if (!ok) continue;
            completed++;
            accuracy += share * Math.Max(0.0, 1.0 - 0.25 * t.Mistakes);   // each mistake costs 25% of this task's share
        }
        int completionPts = Mathf.RoundToInt(25f * completed / total);
        int accuracyPts = Mathf.RoundToInt((float)accuracy);
        Rpc(MethodName.LevelCompleteRpc, completionPts, accuracyPts, completed, total);
    }

    private void SyncTasks()
    {
        var data = new int[Tasks.Count * 4];
        for (int i = 0; i < Tasks.Count; i++)
        {
            var t = Tasks[i];
            data[i * 4] = t.Progress; data[i * 4 + 1] = t.Done ? 1 : 0;
            data[i * 4 + 2] = t.Failed ? 1 : 0; data[i * 4 + 3] = t.Mistakes;
        }
        Rpc(MethodName.SyncTasksRpc, data);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SyncTasksRpc(int[] data)
    {
        for (int i = 0; i < Tasks.Count && i * 4 + 3 < data.Length; i++)
        {
            var t = Tasks[i];
            t.Progress = data[i * 4]; t.Done = data[i * 4 + 1] == 1;
            t.Failed = data[i * 4 + 2] == 1; t.Mistakes = data[i * 4 + 3];
        }
        Fire(TasksChanged);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void LevelCompleteRpc(int completionPts, int accuracyPts, int completed, int total)
    {
        ClearPause();
        Sfx.Stop(this, "phone_sfx");   // no ringing over the result screen
        LevelFinished = true;
        RecordLevelResult(completionPts + accuracyPts);   // A or S unlocks the next level
        Piano.SetActive(false);
        _endScreen = new LevelResultScreen { CompletionPts = completionPts, AccuracyPts = accuracyPts, Completed = completed, Total = total };
        GetTree().Root.AddChild(_endScreen);
    }

    // ---------- Upside-down sabotage ----------
    private void FlipModule(string module)
    {
        Say($"🦝 The raccoon flipped the {module} upside down! Press FLIP BACK on it.");
        Rpc(MethodName.SyncFlipRpc, module);
    }

    public void RequestUnflip() => RpcId(1, MethodName.UnflipRpc);

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void UnflipRpc()
    {
        if (!Multiplayer.IsServer() || FlippedModule == "") return;
        Rpc(MethodName.SyncFlipRpc, "");
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void SyncFlipRpc(string module)
    {
        FlippedModule = module;
        Fire(FlipChanged);
    }
}