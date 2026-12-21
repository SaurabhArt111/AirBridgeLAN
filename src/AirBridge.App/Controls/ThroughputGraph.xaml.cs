using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace AirBridge.App.Controls;

/// <summary>Lightweight live line/area chart (MB/s over the last ~60 s). No charting library needed.</summary>
public sealed partial class ThroughputGraph : UserControl
{
    private const int Window = 120;          // samples shown (500 ms each)

    public static readonly DependencyProperty SamplesProperty = DependencyProperty.Register(
        nameof(Samples), typeof(IReadOnlyList<double>), typeof(ThroughputGraph),
        new PropertyMetadata(null, (d, _) => ((ThroughputGraph)d).Redraw()));

    public IReadOnlyList<double>? Samples
    {
        get => (IReadOnlyList<double>?)GetValue(SamplesProperty);
        set => SetValue(SamplesProperty, value);
    }

    public ThroughputGraph() => InitializeComponent();

    private void Host_SizeChanged(object sender, SizeChangedEventArgs e) => Redraw();

    private void Redraw()
    {
        double w = Host.ActualWidth, h = Host.ActualHeight;
        var s = Samples;
        if (w < 10 || h < 10 || s == null || s.Count < 2)
        {
            Line.Points = new PointCollection();
            Area.Points = new PointCollection();
            MaxLabel.Text = "";
            return;
        }

        var data = s.Count > Window ? s.Skip(s.Count - Window).ToList() : s.ToList();
        double max = NiceCeiling(Math.Max(1.0, data.Max()));
        MaxLabel.Text = $"{max:0} MB/s";

        double step = w / (Window - 1);
        double x0 = w - (data.Count - 1) * step;        // newest sample on the right edge
        var pts = new PointCollection();
        for (int i = 0; i < data.Count; i++)
            pts.Add(new Point(x0 + i * step, h - 2 - data[i] / max * (h - 6)));

        Line.Points = pts;
        var area = new PointCollection { new Point(x0, h) };
        foreach (var p in pts) area.Add(p);
        area.Add(new Point(w, h));
        Area.Points = area;
    }

    private static double NiceCeiling(double v)
    {
        double[] steps = { 5, 10, 25, 50, 100, 125, 250, 500, 1000, 2500, 5000 };
        return steps.FirstOrDefault(x => x >= v * 1.1, Math.Ceiling(v * 1.1));
    }
}
