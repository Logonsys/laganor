using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using WixToolset.Dtf.WindowsInstaller;

namespace Laganor.Installer;

public static class ConsolePort
{
    private const int DefaultPort = 8443;
    private const string Port = "PORT";
    private const string Chosen = "CONSOLEPORT";
    private const string Done = "CONSOLEPORTDONE";
    private const string Busy = "CONSOLEPORTBUSY";
    private const string Message = "CONSOLEPORTMESSAGE";
    private const string Error = "CONSOLEPORTERROR";
    private const string Valid = "CONSOLEPORTVALID";
    private const string FinishText = "WIXUI_EXITDIALOGOPTIONALTEXT";

    [CustomAction]
    public static ActionResult ShowConsoleAddress(Session session)
    {
        if (ConsoleAddress() is { } address)
        {
            session.Log($"Laganor: console.url holds {address.Url}.");
            session[FinishText] = FinishPage(address.Url);
        }

        return ActionResult.Success;
    }

    [CustomAction]
    public static ActionResult FindConsolePortForDialog(Session session)
    {
        if (Kept(session))
        {
            return ActionResult.Success;
        }

        var requested = session[Port];
        if (!TryParse(string.IsNullOrWhiteSpace(requested) ? StartPort() : requested, out var port))
        {
            var next = NextFree(DefaultPort);
            session.Log($"Laganor: PORT={requested} is not a port from 1 to 65535.");
            Ask(session, $"\"{requested}\" is not a port. Choose a port from 1 to 65535 for the console.", next);
            return ActionResult.Success;
        }

        var owner = Owner(port);
        if (owner is null)
        {
            Choose(session, port);
            return ActionResult.Success;
        }

        var free = NextFree(port);
        session.Log($"Laganor: port {port} is in use by {owner}; the next free port is {free?.ToString(CultureInfo.InvariantCulture) ?? "none"}.");
        Ask(session, $"Port {port} is in use by {owner}. The Laganor console needs a port of its own on this computer: take the next free one or enter another.", free);
        return ActionResult.Success;
    }

    [CustomAction]
    public static ActionResult CheckConsolePort(Session session)
    {
        session[Valid] = string.Empty;
        if (!TryParse(session[Port], out var port))
        {
            session[Error] = "Enter a port from 1 to 65535.";
            return ActionResult.Success;
        }

        if (Owner(port) is { } owner)
        {
            session[Error] = $"Port {port} is in use by {owner} too.";
            return ActionResult.Success;
        }

        session[Error] = string.Empty;
        Choose(session, port);
        session[Valid] = "1";
        return ActionResult.Success;
    }

    [CustomAction]
    public static ActionResult FindConsolePort(Session session)
    {
        if (session[Done] == "1" || Kept(session))
        {
            return ActionResult.Success;
        }

        var requested = session[Port];
        var named = !string.IsNullOrWhiteSpace(requested);
        if (!TryParse(named ? requested : StartPort(), out var port))
        {
            session.Log($"Laganor: PORT={requested} is not a port from 1 to 65535; the installation stops.");
            return ActionResult.Failure;
        }

        var owner = Owner(port);
        if (owner is null)
        {
            Choose(session, port);
            return ActionResult.Success;
        }

        if (named)
        {
            session.Log($"Laganor: port {port} given with PORT is in use by {owner}; the installation stops. Free the port or give another, for example PORT={NextFree(port)?.ToString(CultureInfo.InvariantCulture) ?? "9443"}.");
            return ActionResult.Failure;
        }

        if (NextFree(port) is not { } free)
        {
            session.Log($"Laganor: port {port} is in use by {owner} and no other port is free; the installation stops.");
            return ActionResult.Failure;
        }

        session.Log($"Laganor: port {port} is in use by {owner}; the console listens on port {free} instead.");
        Choose(session, free);
        return ActionResult.Success;
    }

    private static bool Kept(Session session)
    {
        string? reason = null;
        if (!string.IsNullOrEmpty(session["WIX_UPGRADE_DETECTED"]))
        {
            reason = "an earlier version is installed";
        }
        else if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LAGANOR_SERVER__LISTEN__0")))
        {
            reason = "LAGANOR_SERVER__LISTEN__0 is set";
        }
        else if (ListenInBootstrapFile())
        {
            reason = "laganor.json sets Server:Listen";
        }
        else if (string.IsNullOrWhiteSpace(session[Port]) && ConsoleAddress() is { } left && Owner(left.Port) is null)
        {
            reason = $"an earlier installation left {left.Url} in console.url and its port is free";
        }

        if (reason is null)
        {
            return false;
        }

        session.Log($"Laganor: the console keeps its address because {reason}.");
        session[Chosen] = string.Empty;
        session[Done] = "1";
        return true;
    }

    private static bool ListenInBootstrapFile()
    {
        try
        {
            var path = Path.Combine(DataRoot(), "laganor.json");
            return File.Exists(path) && File.ReadAllText(path).IndexOf("\"Listen\"", StringComparison.OrdinalIgnoreCase) >= 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string DataRoot()
    {
        var home = Environment.GetEnvironmentVariable("LAGANOR_HOME");
        return string.IsNullOrWhiteSpace(home)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Laganor")
            : home!;
    }

    private static (string Url, int Port)? ConsoleAddress()
    {
        try
        {
            var path = Path.Combine(DataRoot(), "console.url");
            if (!File.Exists(path))
            {
                return null;
            }

            foreach (var line in File.ReadAllLines(path))
            {
                if (line.StartsWith("URL=", StringComparison.OrdinalIgnoreCase)
                    && Uri.TryCreate(line.Substring(4).Trim(), UriKind.Absolute, out var uri)
                    && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
                {
                    return (uri.GetLeftPart(UriPartial.Authority), uri.Port);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return null;
    }

    private static string StartPort()
        => (ConsoleAddress()?.Port ?? DefaultPort).ToString(CultureInfo.InvariantCulture);

    private static string FinishPage(string url)
        => $"Laganor runs as a Windows service. Its console is at {url} on this computer; the browser warns about its certificate the first time. "
           + "The first page asks for a one-time setup token: Start menu, Laganor, Laganor setup token.";

    private static void Choose(Session session, int port)
    {
        var text = port.ToString(CultureInfo.InvariantCulture);
        session[Port] = text;
        session[Chosen] = text;
        session[Done] = "1";
        session[FinishText] = FinishPage("https" + Uri.SchemeDelimiter + "localhost:" + text);
    }

    private static void Ask(Session session, string message, int? suggestion)
    {
        session[Busy] = "1";
        session[Message] = message;
        session[Error] = string.Empty;
        session[Port] = suggestion?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private static bool TryParse(string? text, out int port)
        => int.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is >= 1 and <= 65535;

    private static int? NextFree(int after)
    {
        for (var port = after + 1; port <= 65535; port++)
        {
            if (Owner(port) is null)
            {
                return port;
            }
        }

        return null;
    }

    internal static string? Owner(int port)
    {
        if (ListeningProcess(port) is { } pid)
        {
            return pid == 4 ? "Windows (HTTP.sys, used by IIS and other web services)" : ProcessName(pid);
        }

        return CanBind(port) ? null : "Windows (a reserved port range, often Hyper-V or Docker)";
    }

    private static string? ProcessName(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            var name = process.ProcessName;
            return name.Equals("laganord", StringComparison.OrdinalIgnoreCase) ? null : $"{name}.exe (process {pid})";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return $"process {pid}";
        }
    }

    private static bool CanBind(int port)
    {
        foreach (var address in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
        {
            if (address.AddressFamily == AddressFamily.InterNetworkV6 && !Socket.OSSupportsIPv6)
            {
                continue;
            }

            try
            {
                using var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
                socket.Bind(new IPEndPoint(address, port));
            }
            catch (SocketException)
            {
                return false;
            }
        }

        return true;
    }

    private static int? ListeningProcess(int port)
        => ListeningProcess(port, AddressFamilyInet, RowSizeV4, PortOffsetV4, PidOffsetV4)
           ?? ListeningProcess(port, AddressFamilyInet6, RowSizeV6, PortOffsetV6, PidOffsetV6);

    private const int AddressFamilyInet = 2;
    private const int AddressFamilyInet6 = 23;
    private const int TcpTableOwnerPidListener = 3;

    private const int RowSizeV4 = 24;
    private const int PortOffsetV4 = 8;
    private const int PidOffsetV4 = 20;

    private const int RowSizeV6 = 56;
    private const int PortOffsetV6 = 20;
    private const int PidOffsetV6 = 52;

    private static int? ListeningProcess(int port, int family, int rowSize, int portOffset, int pidOffset)
    {
        var size = 0;
        _ = GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, TcpTableOwnerPidListener, 0);
        if (size == 0)
        {
            return null;
        }

        var table = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(table, ref size, false, family, TcpTableOwnerPidListener, 0) != 0)
            {
                return null;
            }

            var rows = Marshal.ReadInt32(table);
            for (var i = 0; i < rows; i++)
            {
                var row = IntPtr.Add(table, 4 + (i * rowSize));
                var raw = Marshal.ReadInt32(row, portOffset);
                var local = ((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF);
                if (local == port)
                {
                    return Marshal.ReadInt32(row, pidOffset);
                }
            }

            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(table);
        }
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool sort, int family, int tableClass, uint reserved);
}
