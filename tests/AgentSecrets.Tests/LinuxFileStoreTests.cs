using System.Runtime.Versioning;
using System.Text;

namespace AgentSecrets.Tests;

/// <summary>A fact that runs only on Linux; elsewhere it is reported as skipped.</summary>
public sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip = "Linux only.";
        }
    }
}

[SupportedOSPlatform("linux")]
public sealed class LinuxFileStoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("agentsecrets-linux-").FullName;

    private string DataDirectory => Path.Combine(_root, "data", "agent-secrets");

    private string KeyDirectory => Path.Combine(_root, "config", "agent-secrets");

    private LinuxFileStore NewStore() => new(DataDirectory, KeyDirectory);

    [LinuxFact]
    public void Round_trips_values_and_lists_names_without_plaintext_on_disk()
    {
        var store = NewStore();
        string secret = Fake.Secret() + " ñ✓ 日本\nwith spaces ";
        store.Set("openai", secret);
        store.Set("github-work", Fake.Secret());

        Assert.Equal(secret, store.Get("openai"));
        Assert.Equal(new[] { "github-work", "openai" }, store.List());
        Assert.True(store.Exists("openai"));
        Assert.False(store.Exists("missing"));
        Assert.Null(store.Get("missing"));
        foreach (string file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain(secret, Encoding.UTF8.GetString(File.ReadAllBytes(file)));
        }
    }

    [LinuxFact]
    public void Creates_private_directories_and_files()
    {
        var store = NewStore();
        store.Set("openai", Fake.Secret());

        UnixFileMode directory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        UnixFileMode file = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Assert.Equal(directory, File.GetUnixFileMode(DataDirectory));
        Assert.Equal(directory, File.GetUnixFileMode(store.SecretsDirectory));
        Assert.Equal(directory, File.GetUnixFileMode(KeyDirectory));
        Assert.Equal(file, File.GetUnixFileMode(store.KeyPath));
        Assert.Equal(file, File.GetUnixFileMode(Path.Combine(store.SecretsDirectory, "openai.secret")));
        Assert.Equal(LinuxFileStore.KeyBytes, new FileInfo(store.KeyPath).Length);
        Assert.Empty(Directory.GetFiles(store.SecretsDirectory, "*.tmp"));
        Assert.Empty(store.PermissionProblems());
    }

    [LinuxFact]
    public void Overwrites_and_removes()
    {
        var store = NewStore();
        store.Set("openai", Fake.Secret());
        string second = Fake.Secret();
        store.Set("openai", second);

        Assert.Equal(second, store.Get("openai"));
        Assert.True(store.Remove("openai"));
        Assert.False(store.Remove("openai"));
        Assert.Empty(store.List());
    }

    [LinuxFact]
    public void A_second_store_on_the_same_folders_reads_the_same_key()
    {
        string secret = Fake.Secret();
        NewStore().Set("openai", secret);

        Assert.Equal(secret, NewStore().Get("openai"));
    }

    [LinuxFact]
    public void Refuses_a_store_that_other_users_can_read_without_showing_values()
    {
        var store = NewStore();
        string secret = Fake.Secret();
        store.Set("openai", secret);
        File.SetUnixFileMode(store.SecretsDirectory, (UnixFileMode)0b111_101_101); // 0755

        var ex = Assert.Throws<SecretStoreException>(() => store.Get("openai"));
        Assert.Contains("chmod 700", ex.Message);
        Assert.DoesNotContain(secret, ex.Message);
        Assert.NotEmpty(store.PermissionProblems());
        Assert.True(store.Exists("openai")); // existence never reads a value
    }

    [LinuxFact]
    public void Refuses_a_key_that_other_users_can_read()
    {
        var store = NewStore();
        store.Set("openai", Fake.Secret());
        File.SetUnixFileMode(store.KeyPath, (UnixFileMode)0b110_100_000); // 0640

        var ex = Assert.Throws<SecretStoreException>(() => store.Get("openai"));
        Assert.Contains("chmod 600", ex.Message);
    }

    [LinuxFact]
    public void A_file_moved_to_another_name_does_not_decrypt()
    {
        var store = NewStore();
        string secret = Fake.Secret();
        store.Set("openai", secret);
        File.Move(Path.Combine(store.SecretsDirectory, "openai.secret"), Path.Combine(store.SecretsDirectory, "github.secret"));

        var ex = Assert.Throws<SecretStoreException>(() => store.Get("github"));
        Assert.Contains("could not be decrypted", ex.Message);
        Assert.DoesNotContain(secret, ex.Message);
    }

    [LinuxFact]
    public void A_missing_key_is_reported_and_never_silently_replaced()
    {
        var store = NewStore();
        store.Set("openai", Fake.Secret());
        File.Delete(store.KeyPath);

        var ex = Assert.Throws<SecretStoreException>(() => store.Get("openai"));
        Assert.Contains("is missing", ex.Message);
        Assert.False(File.Exists(store.KeyPath));
    }

    [LinuxFact]
    public void Refuses_a_symbolic_link_for_the_secrets_directory()
    {
        string elsewhere = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(elsewhere, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Directory.CreateDirectory(DataDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Directory.CreateSymbolicLink(Path.Combine(DataDirectory, "secrets"), elsewhere);

        var ex = Assert.Throws<SecretStoreException>(() => NewStore().Set("openai", Fake.Secret()));
        Assert.Contains("symbolic link", ex.Message);
        Assert.Empty(Directory.GetFiles(elsewhere));
    }

    [LinuxFact]
    public void Rejects_empty_values()
    {
        Assert.Throws<SecretStoreException>(() => NewStore().Set("openai", ""));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
