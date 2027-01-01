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
    /// <summary>Devices outside the disc; more than this are listed below.</summary>
    public const int Seats = 6;
    public const int FavoriteSeats = TransferHubViewModel.MaxFavorites;

    private const double IdleSize = 250, ActiveWidth = 860, ActiveHeight = 540, FavoriteRadius = 162, AvatarWidth = 120, AvatarCentreY = 40, SlotSize = 60;
    // Degrees, clockwise from the right; the title of the disc is at the top.
    private static readonly double[] FavoriteAngles = { 212, 328, 152, 28, 90 };
    // Outside, left and right in turn. A device keeps its seat until it leaves.
    private static readonly (double X, double Y)[] Outside = { (-352, -20), (352, -20), (-322, -185), (322, -185), (-322, 165), (322, 165) };

    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive), typeof(bool), typeof(RadarView), new PropertyMetadata(false, (d, _) => ((RadarView)d).Apply()));
    public static readonly DependencyProperty PeersProperty = DependencyProperty.Register(
        nameof(Peers), typeof(ObservableCollection<PeerViewModel>), typeof(RadarView), new PropertyMetadata(null, (d, e) => ((RadarView)d).Attach(e.OldValue, e.NewValue)));
    public static readonly DependencyProperty FavoritesProperty = DependencyProperty.Register(
        nameof(Favorites), typeof(ObservableCollection<PeerViewModel>), typeof(RadarView), new PropertyMetadata(null, (d, e) => ((RadarView)d).Attach(e.OldValue, e.NewValue)));

    public bool IsActive { get => (bool)GetValue(IsActiveProperty); set => SetValue(IsActiveProperty, value); }
    /// <summary>The devices outside the disc.</summary>
    public ObservableCollection<PeerViewModel> Peers { get => (ObservableCollection<PeerViewModel>)GetValue(PeersProperty); set => SetValue(PeersProperty, value); }
    /// <summary>The devices on the disc, in the order in which they were added.</summary>
    public ObservableCollection<PeerViewModel> Favorites { get => (ObservableCollection<PeerViewModel>)GetValue(FavoritesProperty); set => SetValue(FavoritesProperty, value); }

    /// <summary>An empty place on the disc was clicked.</summary>
    public event Action<FrameworkElement>? EmptySeatClicked;

    private readonly Ellipse[] _rings;
    private readonly PeerAvatar?[] _seats = new PeerAvatar?[Seats], _favorites = new PeerAvatar?[FavoriteSeats];
    private readonly Button[] _empty = new Button[FavoriteSeats];
    private bool _loaded;

    public RadarView()
    {
        InitializeComponent();
        _rings = new[] { Ring1, Ring2, Ring3 };
        for (int i = 0; i < FavoriteSeats; i++) _empty[i] = CreateEmptySeat(i);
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

    private static (double X, double Y) FavoriteSeat(int i)
    {
        double angle = FavoriteAngles[i] * Math.PI / 180;
        return (FavoriteRadius * Math.Cos(angle), FavoriteRadius * Math.Sin(angle));
    }

    private Button CreateEmptySeat(int i)
    {
        var b = new Button
        {
            Width = SlotSize, Height = SlotSize, CornerRadius = new CornerRadius(SlotSize / 2), Padding = new Thickness(0), Opacity = 0.6,
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(1),
            Content = new FontIcon { Glyph = "\uE710", FontSize = 16 },
        };
        ToolTipService.SetToolTip(b, "Add a favorite");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, "Add a favorite");
        b.Click += (_, _) => EmptySeatClicked?.Invoke(b);
        var (x, y) = FavoriteSeat(i);
        Canvas.SetLeft(b, ActiveWidth / 2 + x - SlotSize / 2);
        Canvas.SetTop(b, ActiveHeight / 2 + y - SlotSize / 2);
        return b;
    }

    private void Place(PeerAvatar?[] seats, int i, PeerViewModel peer, double x, double y)
    {
        var avatar = seats[i] = new PeerAvatar(peer);
        Canvas.SetLeft(avatar, ActiveWidth / 2 + x - AvatarWidth / 2);
        Canvas.SetTop(avatar, ActiveHeight / 2 + y - AvatarCentreY);
        Orbit.Children.Add(avatar);
        FadeIn(avatar);
    }

    private void Seat()
    {
        // The disc: place number = position in the list.
        var favorites = (Favorites ?? new()).Take(FavoriteSeats).ToList();
        for (int i = 0; i < FavoriteSeats; i++)
        {
            var wanted = i < favorites.Count ? favorites[i] : null;
            if (_favorites[i] is { } a && a.Peer != wanted) { Orbit.Children.Remove(a); _favorites[i] = null; }
            if (wanted != null && _favorites[i] == null) { var (x, y) = FavoriteSeat(i); Place(_favorites, i, wanted, x, y); }
            bool empty = Orbit.Children.Contains(_empty[i]);
            if (wanted == null && !empty) Orbit.Children.Add(_empty[i]); else if (wanted != null && empty) Orbit.Children.Remove(_empty[i]);
        }

        var shown = (Peers ?? new()).Take(Seats).ToList();
        for (int i = 0; i < Seats; i++)
            if (_seats[i] is { } a && !shown.Contains(a.Peer)) { Orbit.Children.Remove(a); _seats[i] = null; }
        foreach (var peer in shown.Where(p => _seats.All(s => s?.Peer != p)))
        {
            int seat = Array.IndexOf(_seats, null);
            if (seat < 0) break;
            Place(_seats, seat, peer, Outside[seat].X, Outside[seat].Y);
        }
        ShowTitles();
    }

    private void ShowTitles()
    {
        Disc.Visibility = FavoritesTitle.Visibility = Orbit.Visibility = IsActive ? Visibility.Visible : Visibility.Collapsed;
        OthersTitle.Visibility = IsActive && _seats.Any(s => s != null) ? Visibility.Visible : Visibility.Collapsed;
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
        foreach (var r in _rings) r.Width = r.Height = IsActive ? 500 : 240;
        ShowTitles();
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
