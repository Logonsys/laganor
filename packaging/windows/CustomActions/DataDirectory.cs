using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using WixToolset.Dtf.WindowsInstaller;

namespace Laganor.Installer;

public static class DataDirectory
{
    [CustomAction]
    public static ActionResult PrepareDataDirectory(Session session)
    {
        var data = session.CustomActionData;
        var cli = data["Cli"];
        var arguments = $"local prepare-service --account \"{data["Account"]}\"";
        if (data.TryGetValue("Port", out var port) && !string.IsNullOrWhiteSpace(port))
        {
            arguments += " --port " + port.Trim();
        }

        session.Log($"Laganor: running {cli} {arguments}");
        var start = new ProcessStartInfo(cli, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(cli),
        };

        int exitCode;
        string output;
        string error;
        try
        {
            using var process = Process.Start(start)!;
            var reading = process.StandardOutput.ReadToEndAsync();
            error = process.StandardError.ReadToEnd();
            output = reading.Result;
            process.WaitForExit();
            exitCode = process.ExitCode;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            output = string.Empty;
            error = ex.Message;
            exitCode = -1;
        }

        foreach (var line in (output + "\n" + error).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            session.Log("laganor: " + line);
        }

        if (exitCode == 0)
        {
            return ActionResult.Success;
        }

        var reason = (string.IsNullOrWhiteSpace(error) ? output : error).Trim();
        session.Log($"Laganor: prepare-service exited with {exitCode}.");
        using var record = new Record(1) { FormatString = "[1]" };
        record[1] = reason;
        session.Message(InstallMessage.Error | (InstallMessage)MessageButtons.OK | (InstallMessage)MessageIcon.Error, record);
        return ActionResult.Failure;
    }
}
