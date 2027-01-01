using AirBridge.App.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace AirBridge.App.Services;

/// <summary>What can be done with one device.</summary>
public static class PeerMenu
{
    public static MenuFlyout Create(PeerViewModel peer, IntPtr owner)
    {
        var hub = AppServices.Hub;
        var menu = new MenuFlyout();
        void Add(string text, string glyph, Action run)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
            item.Click += (_, _) => run();
            menu.Items.Add(item);
        }

        menu.Items.Add(new MenuFlyoutItem { Text = peer.Details, IsEnabled = false });
        if (peer.IsGuest) return menu;
        menu.Items.Add(new MenuFlyoutSeparator());
        if (peer.IsAway) { Add("Remove from favorites", "\uE8D9", () => hub.ToggleFavorite(peer)); return menu; }
        Add("Send files…", "\uE8A5", () => { var f = App.Flyout.Hold(() => NativeDialogs.PickFiles(owner)); if (f.Length > 0) hub.SendTo(peer, f); });
        Add("Send a folder…", "\uE8B7", () => { if (App.Flyout.Hold(() => NativeDialogs.PickFolder(owner, "Choose a folder to send")) is { } f) hub.SendTo(peer, new[] { f }); });
        Add("Send what I copied", "\uE77F", async () =>
        {
            string problem = await ClipboardService.PasteAsync();
            if (problem.Length > 0) hub.Message = problem; else hub.SendPendingToCommand.Execute(peer);
        });
        menu.Items.Add(new MenuFlyoutSeparator());
        if (peer.CanBeFavorite) Add(peer.IsFavorite ? "Remove from favorites" : "Add to favorites", peer.IsFavorite ? "\uE8D9" : "\uE734", () => hub.ToggleFavorite(peer));
        Add(peer.IsDefault ? "Ask me again where to send" : "Always send here without asking me", peer.IsDefault ? "\uE735" : "\uE724", () => hub.ToggleDefault(peer));
        return menu;
    }
}
