using System.Diagnostics;
using System.Globalization;

var self = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "fake");
if (args is ["--version"])
{
    var versionFile = Path.Combine(AppContext.BaseDirectory, "fake-version.txt");
    var version = File.Exists(versionFile) ? File.ReadAllText(versionFile).Trim() : "0.0";
    Console.WriteLine($"{self} (PostgreSQL) {version}");
    return 0;
}

var mode = Environment.GetEnvironmentVariable("LAGANOR_FAKE_MODE") ?? "ok";
switch (mode)
{
    case "fail":
        foreach (var line in (Environment.GetEnvironmentVariable("LAGANOR_FAKE_STDERR") ?? "").Split('|'))
        {
            Console.Error.WriteLine(line);
        }

        return int.Parse(Environment.GetEnvironmentVariable("LAGANOR_FAKE_EXIT") ?? "1", CultureInfo.InvariantCulture);
    case "hang":
        var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["child"])
        {
            UseShellExecute = false,
            Environment = { ["LAGANOR_FAKE_MODE"] = "child" },
        })!;
        File.WriteAllText(Environment.GetEnvironmentVariable("LAGANOR_FAKE_PIDFILE")!, child.Id.ToString(CultureInfo.InvariantCulture));
        WriteOutput(args, 1000);
        Thread.Sleep(Timeout.Infinite);
        return 0;
    case "child":
        Thread.Sleep(Timeout.Infinite);
        return 0;
    case "write":
        var chunks = int.Parse(Environment.GetEnvironmentVariable("LAGANOR_FAKE_CHUNKS") ?? "3", CultureInfo.InvariantCulture);
        for (var i = 0; i < chunks; i++)
        {
            WriteOutput(args, 1000);
            Thread.Sleep(300);
        }

        return 0;
    case "env":
        foreach (var name in Environment.GetEnvironmentVariables().Keys.Cast<string>().Order(StringComparer.Ordinal))
        {
            if (name.StartsWith("PG", StringComparison.OrdinalIgnoreCase) || name.StartsWith("LC_", StringComparison.Ordinal))
            {
                Console.WriteLine($"{name}={Environment.GetEnvironmentVariable(name)}");
            }
        }

        Console.WriteLine("CWD=" + Environment.CurrentDirectory);
        Console.WriteLine("ARGS=" + string.Join(' ', args));
        return 0;
    default:
        return 0;
}

static void WriteOutput(string[] args, int bytes)
{
    var file = args.FirstOrDefault(a => a.StartsWith("--file=", StringComparison.Ordinal))?["--file=".Length..];
    if (file is null)
    {
        return;
    }

    using var stream = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
    stream.Write(new byte[bytes]);
}
