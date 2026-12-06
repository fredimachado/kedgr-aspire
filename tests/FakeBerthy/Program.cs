using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

// Records how it was called to <manifest-dir>/fake-berthy.json, prints one marker line to stdout and one to stderr,
// then exits with the code in <manifest-dir>/fake-berthy-exit, or 0 when that file is absent. DeployStepTests reads
// both files. BerthyProcessTests select a misbehaviour with <manifest-dir>/fake-berthy-mode:
//   flood       write 2 MiB to stdout, more than a pipe holds, before exiting
//   descendant  leave behind a copy of itself that holds stdout and keeps writing to it, then exit. The copy is a
//               grandchild whose parent has already exited, so killing this process's tree cannot reach it.
//   block       print its pid, then run until it is killed
//   stdin       print its pid, read stdin to its end, then print how many bytes it held
// Called as "image inspect …", it stands in for the docker CLI instead; called as "destroy …", which takes no
// --manifest-dir, it records to its own folder. See those cases below.
switch (args)
{
    case ["--intermediate", var launcher]:
        // Standard streams that are not redirected are inherited, on Windows as on Linux.
        using (var descendant = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--descendant") { UseShellExecute = false })!)
        {
            Console.WriteLine($"fake berthy: descendant {descendant.Id} launcher {launcher}");
        }

        return 0;
    case ["image", "inspect", ..]:
        // Stands in for docker image inspect. A test runs a copy of this program from a folder of its own, which holds
        // what to print and the exit code, and receives the arguments in fake-cli.json.
        var cliFolder = Path.GetDirectoryName(Environment.ProcessPath)!;
        File.WriteAllText(Path.Combine(cliFolder, "fake-cli.json"), JsonSerializer.Serialize(args));
        Console.Write(File.ReadAllText(Path.Combine(cliFolder, "fake-cli-stdout")));
        var cliExit = Path.Combine(cliFolder, "fake-cli-exit");
        return File.Exists(cliExit) ? int.Parse(File.ReadAllText(cliExit).Trim(), CultureInfo.InvariantCulture) : 0;
    case ["destroy", ..]:
        // Stands in for berthy destroy. A test runs a copy of this program from a folder of its own: each call appends
        // its arguments as one JSON line to fake-destroy.jsonl, and exits with the code in fake-destroy-dry-run-exit
        // for a dry run, or fake-destroy-exit otherwise.
        var destroyFolder = Path.GetDirectoryName(Environment.ProcessPath)!;
        var dryRun = args.Contains("--dry-run");
        File.AppendAllText(Path.Combine(destroyFolder, "fake-destroy.jsonl"), JsonSerializer.Serialize(args) + Environment.NewLine);
        Console.WriteLine(dryRun ? "fake berthy: destroy plan" : "fake berthy: destroyed");
        Console.Error.WriteLine("fake berthy: destroy stderr marker");
        var destroyExit = Path.Combine(destroyFolder, dryRun ? "fake-destroy-dry-run-exit" : "fake-destroy-exit");
        return File.Exists(destroyExit) ? int.Parse(File.ReadAllText(destroyExit).Trim(), CultureInfo.InvariantCulture) : 0;
    case ["--descendant"]:
        // Writes to the inherited stdout until the test kills it, or 10 minutes pass.
        var deadline = DateTime.UtcNow.AddMinutes(10);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                Console.WriteLine("fake berthy descendant: still writing");
            }
            catch (IOException)
            {
                return 0;
            }

            Thread.Sleep(100);
        }

        return 0;
}

var index = Array.IndexOf(args, "--manifest-dir");
if (index < 0 || index + 1 >= args.Length)
{
    Console.Error.WriteLine("fake berthy: --manifest-dir is missing.");
    return 64;
}

var directory = args[index + 1];
var call = new
{
    Args = args,
    ManifestExisted = File.Exists(Path.Combine(directory, "berthy.yml")),
    BerthyConfig = Environment.GetEnvironmentVariable("BERTHY_CONFIG"),
    TokenStore = Environment.GetEnvironmentVariable("BERTHY_TOKEN_STORE"),
    BerthyEnvSet = Environment.GetEnvironmentVariable("BERTHY_ENV") is not null,
};
File.WriteAllText(Path.Combine(directory, "fake-berthy.json"), JsonSerializer.Serialize(call, JsonSerializerOptions.Web));
Console.WriteLine("fake berthy: deploy recorded");
Console.Error.WriteLine("fake berthy: stderr marker");

var modeFile = Path.Combine(directory, "fake-berthy-mode");
switch (File.Exists(modeFile) ? File.ReadAllText(modeFile).Trim() : "")
{
    case "flood":
        var line = new string('x', 1023);
        for (var i = 0; i < 2048; i++)
        {
            Console.WriteLine(line);
        }

        break;
    case "block":
        // Runs until it is killed: no timer, only a handle nothing sets.
        Console.WriteLine($"fake berthy: blocking {Environment.ProcessId}");
        using (var never = new ManualResetEventSlim())
        {
            never.Wait();
        }

        return 0;
    case "stdin":
        Console.WriteLine($"fake berthy: reading stdin {Environment.ProcessId}");
        var buffer = new byte[4096];
        long total = 0;
        using (var stdin = Console.OpenStandardInput())
        {
            for (int read; (read = stdin.Read(buffer)) > 0;)
            {
                total += read;
            }
        }

        Console.WriteLine($"fake berthy: stdin held {total} bytes");
        break;
    case "descendant":
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        start.ArgumentList.Add("--intermediate");
        start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        using (var intermediate = Process.Start(start)!)
        {
            intermediate.WaitForExit();
        }

        return 0;
}

var exitFile = Path.Combine(directory, "fake-berthy-exit");
return File.Exists(exitFile) ? int.Parse(File.ReadAllText(exitFile).Trim(), CultureInfo.InvariantCulture) : 0;
