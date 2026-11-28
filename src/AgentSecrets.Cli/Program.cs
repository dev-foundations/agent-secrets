using AgentSecrets;
using AgentSecrets.Cli;

ISecretStore store;
if (OperatingSystem.IsWindows())
{
    store = new WindowsCredentialStore();
}
else if (OperatingSystem.IsMacOS())
{
    store = new MacKeychainStore();
}
else if (OperatingSystem.IsLinux())
{
    store = new LinuxFileStore();
}
else
{
    Console.Error.WriteLine("agent-secrets: this version supports Windows (Credential Manager), macOS (Keychain) and Linux (an encrypted file store) only.");
    return ExitCodes.Error;
}

var context = new CliContext
{
    Store = store,
    Out = Console.Out,
    Error = Console.Error,
    In = Console.In,
    InputRedirected = Console.IsInputRedirected,
    ReadSecretInteractive = ConsoleSecretReader.Read,
    WorkingDirectory = Environment.CurrentDirectory,
};

return CliApp.Run(args, context);
