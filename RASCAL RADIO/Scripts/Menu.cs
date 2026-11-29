using Godot;
using System;

public partial class Menu : Control
{
    [Export] public Button PlayButton { get; set; }
    [Export] public Button CreditsButton { get; set; }
    [Export] public Button SettingsButton { get; set; }
    [Export] public Button QuitButton { get; set; }
    [Export] public ColorRect Fade { get; set; }
    [Export] public AudioStreamPlayer StartSfx { get; set; }

    // Assign the "TextureRect" node (the background image) so it can drift slowly
    [Export] public TextureRect BackgroundRect { get; set; }

    // ---- settings radio popup ----
    [Export] public PackedScene RadioScene { get; set; }   // optional: otherwise loads RadioScenePath
    [Export] public string RadioScenePath { get; set; } = "res://scenes/settings/radio.tscn";

    // ---- background music ----
    [Export] public AudioStream Music { get; set; }   // optional: otherwise loads MusicPath
    [Export] public string MusicPath { get; set; } = "res://assets/sfx/bgm/main.mp3";
    [Export(PropertyHint.Range, "-40,6,0.5")] public float MusicVolumeDb { get; set; } = -8f;
    [Export] public float MusicFadeInSeconds { get; set; } = 1.5f;

    private AudioStreamPlayer _music;
    private CanvasLayer _settingsLayer;

    private const string LobbyScenePath = "res://scenes/lobby.tscn";
    private const string CreditsScenePath = "res://scenes/credits.tscn";

    private bool _isTransitioning = false;

    public override void _Ready()
    {
        SettingsButton ??= FindChild("SettingsButton", true, false) as Button;
        StartMusic();

        if (Fade != null)
        {
            Fade.Color = new Color(0, 0, 0, 0);
            Fade.MouseFilter = Control.MouseFilterEnum.Ignore;
        }

        if (PlayButton == null || QuitButton == null)
        {
            GD.PrintErr("Assign PlayButton and QuitButton in the Inspector!");
            return;
        }

        PlayButton.Pressed += () => TransitionTo(LobbyScenePath);
        QuitButton.Pressed += OnQuitButtonPressed;

        if (CreditsButton != null)
            CreditsButton.Pressed += () => TransitionTo(CreditsScenePath);
        else
            GD.PrintErr("CreditsButton is not assigned in the Inspector.");

        if (SettingsButton != null)
            SettingsButton.Pressed += OpenSettings;
        else
            GD.PrintErr("SettingsButton is not assigned in the Inspector.");
    }

    private void StartMusic()
    {
        Music ??= ResourceLoader.Exists(MusicPath) ? GD.Load<AudioStream>(MusicPath) : null;
        if (Music == null)
        {
            GD.PrintErr($"Menu: music not found at {MusicPath}");
            return;
        }

        // loop the track (works for mp3 / ogg / wav)
        if (Music is AudioStreamMP3 mp3) mp3.Loop = true;
        else if (Music is AudioStreamOggVorbis ogg) ogg.Loop = true;
        else if (Music is AudioStreamWav wav) wav.LoopMode = AudioStreamWav.LoopModeEnum.Forward;

        _music = new AudioStreamPlayer
        {
            Stream = Music,
            VolumeDb = -40f,
            Bus = AudioSettingsManager.BgmBusName
        };
        AddChild(_music);   // child of the menu scene, so it stops by itself when the scene is left
        _music.Play();

        CreateTween().TweenProperty(_music, "volume_db", MusicVolumeDb, MusicFadeInSeconds);
    }

    // Shared by Play and Credits: same sound, same fade to black, then change scene.
    // Buttons are not disabled; _isTransitioning just ignores extra clicks.
    private async void TransitionTo(string scenePath)
    {
        if (_isTransitioning)
            return;

        _isTransitioning = true;

        StartSfx?.Play();

        // music fades out together with the screen
        if (_music != null)
            CreateTween().TweenProperty(_music, "volume_db", -40f, 1.5f);

        if (Fade != null)
        {
            Tween tween = CreateTween();
            tween.TweenProperty(Fade, "color:a", 1.0f, 1.5f);
            await ToSignal(tween, Tween.SignalName.Finished);
        }

        Error result = GetTree().ChangeSceneToFile(scenePath);

        if (result != Error.Ok)
        {
            GD.PrintErr($"Failed to load scene {scenePath}: {result}");
            _isTransitioning = false;
            if (_music != null) CreateTween().TweenProperty(_music, "volume_db", MusicVolumeDb, 0.5f);
        }
    }

    // ---- settings popup ----

    private void OpenSettings()
    {
        if (_isTransitioning || _settingsLayer != null)
            return;

        RadioScene ??= ResourceLoader.Exists(RadioScenePath) ? GD.Load<PackedScene>(RadioScenePath) : null;
        if (RadioScene == null)
        {
            GD.PrintErr($"Menu: radio scene not found at {RadioScenePath}");
            return;
        }

        _settingsLayer = new CanvasLayer { Layer = 50 };
        AddChild(_settingsLayer);

        // dimmer: blocks the menu behind it, closes the popup when clicked outside the radio
        var dimmer = new ColorRect
        {
            Color = new Color(0, 0, 0, 0.6f),
            MouseFilter = Control.MouseFilterEnum.Stop
        };
        dimmer.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _settingsLayer.AddChild(dimmer);

        var radio = RadioScene.Instantiate<RadioSettings>();
        _settingsLayer.AddChild(radio);   // _Ready runs here
        radio.SetProcessInput(true);      // RadioSettings turns this off in _Ready; needed for the volume slider

        // center the radio on screen (keeps its authored internal layout)
        Rect2 bounds = radio.GetRadioBounds();
        Vector2 viewportCenter = GetViewportRect().Size / 2f;
        radio.Position += viewportCenter - (bounds.Position + bounds.Size / 2f);

        dimmer.GuiInput += @event =>
        {
            if (@event is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left)
            {
                // radio artwork ignores the mouse, so clicks on its body land here; don't close for those
                if (!radio.GetRadioBounds().HasPoint(mb.GlobalPosition))
                    CloseSettings();
            }
        };
    }

    private void CloseSettings()
    {
        _settingsLayer?.QueueFree();
        _settingsLayer = null;
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (_settingsLayer != null && @event.IsActionPressed("ui_cancel"))
        {
            CloseSettings();
            GetViewport().SetInputAsHandled();
        }
    }

    private void OnQuitButtonPressed()
    {
        if (_isTransitioning)
            return;

        GD.Print("Backend Event: Exit requested. Safely terminating engine lifecycle...");
        GetTree().Quit();
    }
}