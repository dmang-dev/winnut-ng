using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using WinNutNg.App.Localization;
using Forms = System.Windows.Forms;

namespace WinNutNg.App.Services;

/// <summary>The notification-area icon, its menu and its notifications.</summary>
public sealed partial class TrayIconService : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly TrayIconRenderer _renderer = new();
    private readonly AppController _controller;
    private Window? _menuHost;

    public TrayIconService(AppController controller)
    {
        _controller = controller;
        _icon = new Forms.NotifyIcon
        {
            Text = "WinNUT-ng",
            Icon = _renderer.Render(TrayState.Disconnected, null),
            Visible = true,
        };
        _icon.MouseUp += OnMouseUp;
        _icon.BalloonTipClicked += (_, _) => _controller.ShowMainWindow();
    }

    public void Update(TrayState state, double? charge, string tooltip)
    {
        _icon.Icon = _renderer.Render(state, charge);

        // The shell truncates tooltips at 127 characters and WinForms throws above that.
        _icon.Text = tooltip.Length <= 127 ? tooltip : tooltip[..126] + "…";
    }

    public void Notify(string title, string text, bool important)
    {
        _icon.ShowBalloonTip(important ? 15_000 : 5_000, title, text, important ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);
    }

    private void OnMouseUp(object? sender, Forms.MouseEventArgs e)
    {
        if (e.Button == Forms.MouseButtons.Left)
        {
            _controller.ToggleMainWindow();
        }
        else if (e.Button == Forms.MouseButtons.Right)
        {
            ShowMenu();
        }
    }

    private void ShowMenu()
    {
        // A WPF menu only closes on outside clicks if one of our windows is in the foreground.
        _menuHost ??= CreateMenuHost();
        SetForegroundWindow(new WindowInteropHelper(_menuHost).Handle);

        var menu = new ContextMenu { Placement = PlacementMode.MousePoint };
        foreach (var ups in _controller.Main.Upses)
        {
            menu.Items.Add(new MenuItem { Header = ups.Summary, IsEnabled = false });
        }

        if (menu.Items.Count > 0)
        {
            menu.Items.Add(new Separator());
        }

        menu.Items.Add(Item(Loc.Get("Tray_Open"), "", _controller.ShowMainWindow, bold: true));
        menu.Items.Add(Item(Loc.Get("Action_ReconnectAll"), "", () => _ = _controller.ReconnectAllAsync()));
        menu.Items.Add(Item(Loc.Get("Action_Settings"), "", () => _controller.OpenSettings()));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item(Loc.Get("Action_Exit"), "", () => _ = _controller.ExitAsync()));
        menu.IsOpen = true;
    }

    private static MenuItem Item(string header, string glyph, Action onClick, bool bold = false)
    {
        var item = new MenuItem
        {
            Header = header,
            Icon = new TextBlock { Text = glyph, FontFamily = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") },
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        };
        item.Click += (_, _) => onClick();
        return item;
    }

    private static Window CreateMenuHost()
    {
        var host = new Window
        {
            Width = 0,
            Height = 0,
            Left = -32000,
            Top = -32000,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            ShowActivated = false,
            AllowsTransparency = true,
            Background = System.Windows.Media.Brushes.Transparent,
        };
        host.Show();
        return host;
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _renderer.Dispose();
        _menuHost?.Close();
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hWnd);
}
