using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using SwiftMail.Core.Interfaces;

namespace SwiftMail.App.Services;

/// <summary>Opens URLs in the user's default browser (only http, https and mailto).</summary>
public sealed class SystemBrowserLauncher : IBrowserLauncher
{
    public void Open(Uri uri)
    {
        if (uri.Scheme is not ("http" or "https" or "mailto")) throw new InvalidOperationException("Esquema de URL não permitido.");
        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }
}

/// <summary>
/// Sends spoken announcements to screen readers (NVDA, Narrator, JAWS) through UI Automation: a live region plus,
/// where available, a UIA notification event.
/// </summary>
public sealed class Announcer
{
    private TextBlock? _region;

    public void Attach(TextBlock liveRegion)
    {
        _region = liveRegion;
        AutomationProperties.SetLiveSetting(liveRegion, AutomationLiveSetting.Assertive);
    }

    public void Announce(string text, bool important = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var app = Application.Current;
        if (app is null) return;
        app.Dispatcher.BeginInvoke(() =>
        {
            if (_region is null) return;
            _region.Text = text;
            var peer = UIElementAutomationPeer.FromElement(_region) ?? UIElementAutomationPeer.CreatePeerForElement(_region);
            peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            try
            {
                peer?.RaiseNotificationEvent(AutomationNotificationKind.Other,
                    important ? AutomationNotificationProcessing.ImportantMostRecent : AutomationNotificationProcessing.MostRecent, text, "SwiftMail");
            }
            catch (Exception)
            {
                // Notification events need Windows 10 1709+; the live region above still works.
            }
        });
    }
}
