using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Numerics;
using AirBridge.App.ViewModels;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Shapes;

namespace AirBridge.App.Controls;

public sealed partial class RadarView : UserControl
{
    /// <summary>More devices than this are listed below the radar.</summary>
    public const int Seats = 6;

    private const double IdleSize = 250, ActiveWidth = 560, ActiveHeight = 470, OrbitRadius = 158, AvatarWidth = 132, AvatarCentreY = 40;
    // Degrees, clockwise from the right. The first devices sit opposite each other; a device keeps its seat until it leaves.
    private static readonly double[] Angles = { 180, 0, 300, 120, 240, 60 };

    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive), typeof(bool), typeof(RadarView), new PropertyMetadata(false, (d, _) => ((RadarView)d).Apply()));
    public static readonly DependencyProperty PeersProperty = DependencyProperty.Register(
        nameof(Peers), typeof(ObservableCollection<PeerViewModel>), typeof(RadarView), new PropertyMetadata(null, (d, e) => ((RadarView)d).Attach(e.OldValue, e.NewValue)));

    public bool IsActive { get => (bool)GetValue(IsActiveProperty); set => SetValue(IsActiveProperty, value); }
    public ObservableCollection<PeerViewModel> Peers { get => (ObservableCollection<PeerViewModel>)GetValue(PeersProperty); set => SetValue(PeersProperty, value); }

    private readonly Ellipse[] _rings;
    private readonly PeerAvatar?[] _seats = new PeerAvatar?[Seats];
    private bool _loaded;

    public RadarView()
    {
        InitializeComponent();
        _rings = new[] { Ring1, Ring2, Ring3 };
        Loaded += (_, _) => { _loaded = true; Apply(); };
        Unloaded += (_, _) => { _loaded = false; Stop(); };
    }

    // ------------------------------------------------------------------------------------ devices

    private void Attach(object? before, object? now)
    {
        if (before is INotifyCollectionChanged old) old.CollectionChanged -= OnPeersChanged;
        if (now is INotifyCollectionChanged current) current.CollectionChanged += OnPeersChanged;
        Seat();
    }

    private void OnPeersChanged(object? sender, NotifyCollectionChangedEventArgs e) => Seat();

    private void Seat()
    {
        var shown = (Peers ?? new()).Take(Seats).ToList();
        for (int i = 0; i < Seats; i++)
            if (_seats[i] is { } a && !shown.Contains(a.Peer)) { Orbit.Children.Remove(a); _seats[i] = null; }
        foreach (var peer in shown.Where(p => _seats.All(s => s?.Peer != p)))
        {
            int seat = Array.IndexOf(_seats, null);
            if (seat < 0) break;
            var avatar = _seats[seat] = new PeerAvatar(peer);
            double angle = Angles[seat] * Math.PI / 180;
            Canvas.SetLeft(avatar, ActiveWidth / 2 + OrbitRadius * 1.15 * Math.Cos(angle) - AvatarWidth / 2);
            Canvas.SetTop(avatar, ActiveHeight / 2 + OrbitRadius * Math.Sin(angle) - AvatarCentreY);
            Orbit.Children.Add(avatar);
            FadeIn(avatar);
        }
        OrbitRing.Visibility = shown.Count > 0 && IsActive ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void FadeIn(UIElement element)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0f, 0f); fade.InsertKeyFrame(1f, 1f);
        fade.Duration = TimeSpan.FromMilliseconds(250);
        visual.StartAnimation("Opacity", fade);
    }

    // ------------------------------------------------------------------------------------ rings

    /// <summary>The window is hidden or shown: an animation nobody sees still keeps the graphics card awake.</summary>
    public bool IsPaused { get => _paused; set { if (_paused == value) return; _paused = value; Apply(); } }
    private bool _paused;

    private void Apply()
    {
        Field.Width = IsActive ? ActiveWidth : IdleSize;
        Field.Height = IsActive ? ActiveHeight : IdleSize;
        double ring = IsActive ? 440 : 240;
        foreach (var r in _rings) r.Width = r.Height = ring;
        OrbitRing.Width = OrbitRadius * 2 * 1.15; OrbitRing.Height = OrbitRadius * 2;
        Orbit.Visibility = IsActive ? Visibility.Visible : Visibility.Collapsed;
        OrbitRing.Visibility = IsActive && _seats.Any(s => s != null) ? Visibility.Visible : Visibility.Collapsed;
        if (IsActive && _loaded && !_paused) Start(); else Stop();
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
            scale.InsertKeyFrame(0f, new Vector3(0.2f, 0.2f, 1f));
            scale.InsertKeyFrame(1f, Vector3.One, c.CreateLinearEasingFunction());
            Configure(scale, i);

            var fade = c.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0f, 0f);
            fade.InsertKeyFrame(0.15f, 0.45f);
            fade.InsertKeyFrame(1f, 0f);
            Configure(fade, i);

            visual.StartAnimation("Scale", scale);
            visual.StartAnimation("Opacity", fade);
        }
    }

    private static void Configure(KeyFrameAnimation a, int index)
    {
        a.Duration = TimeSpan.FromSeconds(4.5);
        a.DelayTime = TimeSpan.FromSeconds(index * 1.5);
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
