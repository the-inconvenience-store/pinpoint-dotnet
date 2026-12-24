using Pinpoint.Tool;

// The files a container has to be given; see "In Docker" in the README.
var files = Path.Combine(AppContext.BaseDirectory, "pinpoint");
if (args is ["--path"])
{
    Console.WriteLine(files);
    return 0;
}
if (args.Length == 0 || args[0].StartsWith('-'))
{
    await Console.Error.WriteLineAsync("usage: pinpoint-dotnet <command> [arguments]   runs a command with recording on: pinpoint-dotnet dotnet run\n       pinpoint-dotnet --path                  prints where the files for a container are").ConfigureAwait(false);
    return 2;
}
return Launcher.Run(args, Launcher.Variables(files, Environment.CurrentDirectory, Environment.GetEnvironmentVariable));
