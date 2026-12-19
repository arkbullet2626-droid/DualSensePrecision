using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using DualSensePrecision.HID.HidHide;

namespace DualSensePrecision.App.Services;

/// <summary>
/// HidHide only blocks programs that open the controller AFTER hiding starts. A game that was already running keeps
/// its open handle, so it still sees the real controller next to the virtual pad (two players). Restarting the
/// controller's device closes every open handle; when it comes back, HidHide blocks the game and only the virtual
/// pad is left. Restarting a device needs administrator rights, so Windows asks once (UAC) each time the user
/// clicks the button. Unplugging and replugging the controller does the same thing without a prompt.
/// </summary>
public static class ControllerReconnect
{
    public sealed record Result(bool Ok, string Message);

    /// <summary>The top-most hidden entries (restarting a parent restarts everything under it).</summary>
    public static List<string> Roots(IReadOnlyList<string> hidden)
    {
        var set = hidden.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return hidden.Where(id =>
        {
            try { return DeviceTree.ParentOf(id) is not { } p || !set.Contains(p); }
            catch { return true; }
        }).ToList();
    }

    public static async Task<Result> RunAsync()
    {
        var hide = AppServices.Hide;
        if (!hide.IsHiding || hide.Hidden.Count == 0)
            return new Result(false, "Nothing to reconnect: your controller isn't being hidden right now.");

        var roots = Roots(hide.Hidden);
        if (roots.Count == 0) return new Result(false, "Couldn't work out which device to reconnect. Unplug and replug your controller instead.");

        // Keep the controller hidden while it's gone, so the game can't grab it again as it comes back.
        hide.HoldWhileReconnecting(TimeSpan.FromSeconds(20));

        var script = new StringBuilder("$f=0;");
        foreach (var id in roots)
            script.Append("& \"$env:WINDIR\\System32\\pnputil.exe\" /restart-device '").Append(id.Replace("'", "''"))
                  .Append("' | Out-Null; if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne 3010) { $f=1 };");
        script.Append("exit $f");
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script.ToString()));

        try
        {
            using var p = Process.Start(new ProcessStartInfo("powershell.exe",
                $"-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -EncodedCommand {encoded}")
            {
                UseShellExecute = true, // needed for "runas"
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            if (p == null) throw new InvalidOperationException("Windows didn't start the reconnect.");
            await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            if (p.ExitCode != 0)
            {
                AppLog.Warn($"Controller reconnect: pnputil exit {p.ExitCode}");
                hide.HoldWhileReconnecting(TimeSpan.Zero);
                return new Result(false, "Windows couldn't restart the controller (this needs Windows 10 version 2004 or newer). Unplug and replug it instead.");
            }
            AppLog.Info($"Controller reconnected ({roots.Count} device entr{(roots.Count == 1 ? "y" : "ies")})");
            return new Result(true, "Reconnected. Games that were already open no longer see your real controller; press a button in the game to check.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // the user said No to the Windows prompt
        {
            hide.HoldWhileReconnecting(TimeSpan.Zero);
            return new Result(false, "Cancelled. You can also unplug and replug your controller.");
        }
        catch (TimeoutException)
        {
            return new Result(false, "Windows is taking a while to restart the controller. If it doesn't come back, unplug and replug it.");
        }
        catch (Exception ex)
        {
            hide.HoldWhileReconnecting(TimeSpan.Zero);
            AppLog.Error("Controller reconnect failed", ex);
            return new Result(false, "Couldn't reconnect the controller: " + ex.Message + " Unplug and replug it instead.");
        }
    }
}
