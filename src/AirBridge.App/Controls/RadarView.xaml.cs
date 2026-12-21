using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Shapes;

namespace AirBridge.App.Controls;

public sealed partial class RadarView : UserControl
{
    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive), typeof(bool), typeof(RadarView),
        new PropertyMetadata(false, (d, _) => ((RadarView)d).Apply()));

    public bool IsActive { get => (bool)GetValue(IsActiveProperty); set => SetValue(IsActiveProperty, value); }

    private readonly Ellipse[] _rings;

    public RadarView()
    {
        InitializeComponent();
        _rings = new[] { Ring1, Ring2, Ring3 };
        Loaded += (_, _) => Apply();
        Unloaded += (_, _) => Stop();
    }

    private void Apply()
    {
        if (IsActive) Start(); else Stop();
    }

    // Composition animations run on the compositor thread: smooth even while the UI thread is busy hashing/logging.
    private void Start()
    {
        for (int i = 0; i < _rings.Length; i++)
        {
            var visual = ElementCompositionPreview.GetElementVisual(_rings[i]);
            var c = visual.Compositor;
            visual.CenterPoint = new Vector3((float)_rings[i].Width / 2, (float)_rings[i].Height / 2, 0);

            var scale = c.CreateVector3KeyFrameAnimation();
            scale.InsertKeyFrame(0f, new Vector3(0.33f, 0.33f, 1f));
            scale.InsertKeyFrame(1f, Vector3.One, c.CreateLinearEasingFunction());
            Configure(scale, i);

            var fade = c.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0f, 0f);
            fade.InsertKeyFrame(0.15f, 0.55f);
            fade.InsertKeyFrame(1f, 0f);
            Configure(fade, i);

            visual.StartAnimation("Scale", scale);
            visual.StartAnimation("Opacity", fade);
        }
    }

    private static void Configure(KeyFrameAnimation a, int index)
    {
        a.Duration = TimeSpan.FromSeconds(3.6);
        a.DelayTime = TimeSpan.FromSeconds(index * 1.2);
        a.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        a.IterationBehavior = AnimationIterationBehavior.Forever;
    }

    private void Stop()
    {
        // Idle: three faint, static rings.
        for (int i = 0; i < _rings.Length; i++)
        {
            var visual = ElementCompositionPreview.GetElementVisual(_rings[i]);
            visual.StopAnimation("Scale");
            visual.StopAnimation("Opacity");
            visual.CenterPoint = new Vector3((float)_rings[i].Width / 2, (float)_rings[i].Height / 2, 0);
            float s = 0.45f + i * 0.275f;
            visual.Scale = new Vector3(s, s, 1f);
            visual.Opacity = 0.22f;
        }
    }
}
