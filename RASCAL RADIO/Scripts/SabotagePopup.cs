using Godot;

// Centered "SABOTAGE!" popup: scale-up animation, confetti burst, horn + sabotage sfx layered.
// Usage: SabotagePopup.Show(GetTree());   (GameSession.AnnounceSabotage() already does this for everyone)
public partial class SabotagePopup : CanvasLayer
{
    private const string ImagePath = "res://assets/images/sabotage.png";
    private const float ImageSize = 420f;     // popup width in pixels (height keeps the aspect ratio)
    private const double HoldSeconds = 0.7;   // how long it stays after popping in

    private static SabotagePopup _current;

    public static void Show(SceneTree tree)
    {
        if (tree == null) return;
        if (_current != null && IsInstanceValid(_current)) _current.QueueFree();   // a newer sabotage replaces the old popup
        _current = new SabotagePopup();
        tree.Root.AddChild(_current);
    }

    public override void _Ready()
    {
        Layer = 95;   // above gameplay, below the end screens (strike flash is 90)
        ProcessMode = ProcessModeEnum.Always;

        // layered sfx
        Sfx.Play(this, "horn", -4f);
        Sfx.Play(this, "sabotage_sfx", -6f);

        var root = new Control { MouseFilter = Control.MouseFilterEnum.Ignore };
        AddChild(root);
        root.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

        // keeps the popup dead-center whatever the window size
        var center = new CenterContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        root.AddChild(center);
        center.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

        var tex = GD.Load<Texture2D>(ImagePath);
        if (tex == null) GD.PushWarning($"SabotagePopup: missing {ImagePath}");

        float w = ImageSize;
        float h = tex != null ? ImageSize * tex.GetHeight() / tex.GetWidth() : ImageSize * 0.5f;

        var pic = new TextureRect
        {
            Texture = tex,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            CustomMinimumSize = new Vector2(w, h),
            PivotOffset = new Vector2(w / 2f, h / 2f),
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Scale = Vector2.Zero,
            Modulate = new Color(1, 1, 1, 0),
        };
        center.AddChild(pic);

        // confetti is centered on the popup (screen center), drawn behind the image
        var confettiAnchor = new Control { MouseFilter = Control.MouseFilterEnum.Ignore };
        root.AddChild(confettiAnchor);
        root.MoveChild(confettiAnchor, 0);
        confettiAnchor.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.Center);
        SpawnConfetti(confettiAnchor, w, h);

        // raccoon pops up: scale up past full size, settle back, hold, then pop away
        pic.Rotation = Mathf.DegToRad(-6f);
        var tween = CreateTween();
        tween.TweenProperty(pic, "modulate:a", 1f, 0.05);
        tween.Parallel().TweenProperty(pic, "scale", new Vector2(1.18f, 1.18f), 0.22).SetTrans(Tween.TransitionType.Cubic).SetEase(Tween.EaseType.Out);
        tween.Parallel().TweenProperty(pic, "rotation", Mathf.DegToRad(4f), 0.22);
        tween.TweenProperty(pic, "scale", Vector2.One, 0.14).SetTrans(Tween.TransitionType.Sine).SetEase(Tween.EaseType.InOut);
        tween.Parallel().TweenProperty(pic, "rotation", 0f, 0.14);
        tween.TweenInterval(HoldSeconds);
        tween.TweenProperty(pic, "scale", Vector2.Zero, 0.25).SetTrans(Tween.TransitionType.Back).SetEase(Tween.EaseType.In);
        tween.TweenCallback(Callable.From(QueueFree));
    }

    public override void _ExitTree()
    {
        if (_current == this) _current = null;
    }

    private static void SpawnConfetti(Control parent, float w, float h)
    {
        var colors = new Gradient();
        colors.Offsets = new float[] { 0f, 0.2f, 0.4f, 0.6f, 0.8f, 1f };
        colors.Colors = new Color[]
        {
            new Color("ff5a5f"), new Color("ffc233"), new Color("4cd964"),
            new Color("3ec5ff"), new Color("b46bff"), new Color("ff8bd0"),
        };
        colors.InterpolationMode = Gradient.InterpolationModeEnum.Constant;

        // two bursts: a big one right away and a smaller follow-up
        for (int burst = 0; burst < 2; burst++)
        {
            var p = new CpuParticles2D
            {
                Emitting = false,
                OneShot = true,
                Explosiveness = 1f,
                Amount = burst == 0 ? 90 : 50,
                Lifetime = 1.7,
                SpeedScale = 1f,
                EmissionShape = CpuParticles2D.EmissionShapeEnum.Rectangle,
                EmissionRectExtents = new Vector2(w * 0.35f, h * 0.3f),
                Direction = new Vector2(0, -1),
                Spread = 180f,
                Gravity = new Vector2(0, 900),
                InitialVelocityMin = 260f,
                InitialVelocityMax = 620f,
                AngularVelocityMin = -540f,
                AngularVelocityMax = 540f,
                AngleMin = 0f,
                AngleMax = 360f,
                ScaleAmountMin = 5f,
                ScaleAmountMax = 11f,
                ColorInitialRamp = colors,
                DampingMin = 30f,
                DampingMax = 70f,
            };
            parent.AddChild(p);
            if (burst == 0) p.Emitting = true;
            else parent.GetTree().CreateTimer(0.25).Timeout += () => { if (GodotObject.IsInstanceValid(p)) p.Emitting = true; };
        }
    }
}