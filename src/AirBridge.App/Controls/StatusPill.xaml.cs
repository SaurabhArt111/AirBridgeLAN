using AirBridge.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AirBridge.App.Controls;

public sealed partial class StatusPill : UserControl
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(StatusKind), typeof(StatusPill),
        new PropertyMetadata(StatusKind.Protected, (d, _) => ((StatusPill)d).UpdateVisual()));

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(StatusPill),
        new PropertyMetadata("", (d, _) => ((StatusPill)d).UpdateVisual()));

    public StatusKind Kind { get => (StatusKind)GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }

    public StatusPill()
    {
        InitializeComponent();
        Loaded += (_, _) => UpdateVisual();
    }

    private void UpdateVisual()
    {
        Label.Text = Text ?? "";
        VisualStateManager.GoToState(this, Kind.ToString(), true);
    }
}
