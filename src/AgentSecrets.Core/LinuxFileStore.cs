using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace AgentSecrets;

/// <summary>
/// Stores secrets on Linux as one encrypted file per name, for machines without a desktop
/// keyring (servers, SSH sessions, timers). Each value is sealed with AES-256-GCM under a random
/// 256-bit key, and the name is bound into the authentication tag, so files cannot be swapped.
/// </summary>
/// <remarks>
/// <para>Layout (XDG base directories; <c>~/.local/share</c> and <c>~/.config</c> by default):</para>
/// <list type="bullet">
///   <item><c>$XDG_DATA_HOME/agent-secrets/secrets/&lt;name&gt;.secret</c>: magic (8), nonce (12), tag (16), ciphertext.</item>
///   <item><c>$XDG_CONFIG_HOME/agent-secrets/store.key</c>: the 32-byte key, created on first use.</item>
/// </list>
/// <para>Directories must be 0700 and files 0600; the store refuses to work when group or others
/// have any access, or when a path is a symbolic link. Unlike Credential Manager or the Keychain,
/// the operating system does not hold the key: anyone who can read the user's files (that user's
/// processes, root, a copy of both directories) can decrypt. The encryption keeps values out of
/// plaintext files that tools, searches and backups of the data directory would otherwise see.</para>
/// <para>Existence checks and listing look at file names only and never decrypt a value.</para>
/// </remarks>
[SupportedOSPlatform("linux")]
public sealed class LinuxFileStore : ISecretStore
{
    public const string FileExtension = ".secret";
    public const int KeyBytes = 32;
    public const int MaxValueBytes = 1024 * 1024;

    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private static ReadOnlySpan<byte> Magic => "AGSLNX01"u8;
    private static readonly int HeaderBytes = Magic.Length + NonceBytes + TagBytes;

    private const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode GroupOrOther =
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly string _dataDirectory;
    private readonly string _secretsDirectory;
    private readonly string _keyDirectory;
    private readonly string _keyPath;

    /// <param name="dataDirectory">Holds the <c>secrets</c> folder. Default: <c>$XDG_DATA_HOME/agent-secrets</c>.</param>
    /// <param name="keyDirectory">Holds <c>store.key</c>. Default: <c>$XDG_CONFIG_HOME/agent-secrets</c>. Tests pass their own.</param>
    public LinuxFileStore(string? dataDirectory = null, string? keyDirectory = null)
    {
        _dataDirectory = Path.GetFullPath(dataDirectory ?? Path.Combine(XdgDirectory("XDG_DATA_HOME", ".local/share"), "agent-secrets"));
        _keyDirectory = Path.GetFullPath(keyDirectory ?? Path.Combine(XdgDirectory("XDG_CONFIG_HOME", ".config"), "agent-secrets"));
        _secretsDirectory = Path.Combine(_dataDirectory, "secrets");
        _keyPath = Path.Combine(_keyDirectory, "store.key");
    }

    public string BackendName => "Linux file store (AES-256-GCM, files readable only by this user)";

    /// <summary>Where the encrypted values live, for diagnostics.</summary>
    public string SecretsDirectory => _secretsDirectory;

    /// <summary>Where the key lives, for diagnostics.</summary>
    public string KeyPath => _keyPath;

    public void Set(string name, string value)
    {
        if (value.Length == 0)
        {
            throw new SecretStoreException("The secret value is empty.");
        }

        byte[] plaintext;
        try
        {
            plaintext = StrictUtf8.GetBytes(value);
        }
        catch (EncoderFallbackException)
        {
            // Rejected rather than silently altered; the value itself is not echoed.
            throw new SecretStoreException("The secret contains an invalid character (an unpaired UTF-16 surrogate). Nothing was stored.");
        }

        if (plaintext.Length > MaxValueBytes)
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw new SecretStoreException($"The secret is larger than {MaxValueBytes / 1024} KiB. Nothing was stored.");
        }

        byte[]? key = null;
        byte[] file = new byte[HeaderBytes + plaintext.Length];
        try
        {
            key = LoadOrCreateKey();
            EnsurePrivateDirectory(_dataDirectory);
            EnsurePrivateDirectory(_secretsDirectory);

            Magic.CopyTo(file);
            Span<byte> nonce = file.AsSpan(Magic.Length, NonceBytes);
            Span<byte> tag = file.AsSpan(Magic.Length + NonceBytes, TagBytes);
            Span<byte> ciphertext = file.AsSpan(HeaderBytes);
            RandomNumberGenerator.Fill(nonce);
            using (var aes = new AesGcm(key, TagBytes))
            {
                aes.Encrypt(nonce, plaintext, ciphertext, tag, AssociatedData(name));
            }

            WriteAtomically(PathFor(name), file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            throw new SecretStoreException($"The secret could not be stored in {_secretsDirectory}: {ex.GetType().Name}. Nothing was changed.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(file);
            if (key is not null)
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }
    }

    public string? Get(string name)
    {
        string path = PathFor(name);
        if (!File.Exists(path))
        {
            return null;
        }

        byte[]? key = null;
        byte[]? file = null;
        byte[]? plaintext = null;
        try
        {
            CheckPrivate(_secretsDirectory, directory: true);
            CheckPrivate(path, directory: false);
            file = ReadSmallFile(path, HeaderBytes + MaxValueBytes);
            if (file.Length <= HeaderBytes || !file.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            {
                throw new SecretStoreException($"Secret '{name}' is not in a format this version understands. Set it again.");
            }

            key = LoadExistingKey()
                ?? throw new SecretStoreException($"Secret '{name}' exists but the key {_keyPath} is missing, so it cannot be decrypted. Restore the key or set the secret again.");
            plaintext = new byte[file.Length - HeaderBytes];
            using (var aes = new AesGcm(key, TagBytes))
            {
                aes.Decrypt(
                    file.AsSpan(Magic.Length, NonceBytes),
                    file.AsSpan(HeaderBytes),
                    file.AsSpan(Magic.Length + NonceBytes, TagBytes),
                    plaintext,
                    AssociatedData(name));
            }

            return StrictUtf8.GetString(plaintext);
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new SecretStoreException($"Secret '{name}' could not be decrypted: the file is damaged, belongs to another name, or the key changed. Set it again.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or DecoderFallbackException)
        {
            throw new SecretStoreException($"Secret '{name}' could not be read: {ex.GetType().Name}.");
        }
        finally
        {
            if (key is not null)
            {
                CryptographicOperations.ZeroMemory(key);
            }

            if (file is not null)
            {
                CryptographicOperations.ZeroMemory(file);
            }

            if (plaintext is not null)
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
    }

    public bool Exists(string name) => File.Exists(PathFor(name));

    public bool Remove(string name)
    {
        string path = PathFor(name);
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SecretStoreException($"Secret '{name}' could not be removed: {ex.GetType().Name}.");
        }
    }

    public IReadOnlyList<string> List()
    {
        if (!Directory.Exists(_secretsDirectory))
        {
            return [];
        }

        try
        {
            CheckPrivate(_secretsDirectory, directory: true);
            return Directory.EnumerateFiles(_secretsDirectory, "*" + FileExtension)
                .Select(path => Path.GetFileName(path)[..^FileExtension.Length])
                .Where(SecretName.IsValid)
                .Select(name => name.ToLowerInvariant())
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SecretStoreException($"The secrets in {_secretsDirectory} could not be listed: {ex.GetType().Name}.");
        }
    }

    /// <summary>Problems with the store's permissions, for <c>doctor</c>. Reads no value.</summary>
    public IReadOnlyList<string> PermissionProblems()
    {
        var problems = new List<string>();
        foreach (var (path, directory) in new[] { (_dataDirectory, true), (_secretsDirectory, true), (_keyDirectory, true), (_keyPath, false) })
        {
            if (!Path.Exists(path))
            {
                continue;
            }

            try
            {
                CheckPrivate(path, directory);
            }
            catch (SecretStoreException ex)
            {
                problems.Add(ex.Message);
            }
        }

        return problems;
    }

    private string PathFor(string name) => Path.Combine(_secretsDirectory, name + FileExtension);

    private static byte[] AssociatedData(string name)
    {
        byte[] nameBytes = Encoding.ASCII.GetBytes(name); // names are validated ASCII (SecretName)
        byte[] data = new byte[Magic.Length + nameBytes.Length];
        Magic.CopyTo(data);
        nameBytes.CopyTo(data, Magic.Length);
        return data;
    }

    private byte[] LoadOrCreateKey()
    {
        byte[]? existing = LoadExistingKey();
        if (existing is not null)
        {
            return existing;
        }

        EnsurePrivateDirectory(_keyDirectory);
        byte[] key = RandomNumberGenerator.GetBytes(KeyBytes);
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = PrivateFile };
            using (var stream = new FileStream(_keyPath, options))
            {
                stream.Write(key);
                stream.Flush(flushToDisk: true);
            }

            return key;
        }
        catch (IOException) when (File.Exists(_keyPath))
        {
            // Another agent-secrets process created the key first: use theirs.
            CryptographicOperations.ZeroMemory(key);
            return LoadExistingKey() ?? throw new SecretStoreException($"The key {_keyPath} could not be read.");
        }
    }

    private byte[]? LoadExistingKey()
    {
        if (!File.Exists(_keyPath))
        {
            return null;
        }

        CheckPrivate(_keyDirectory, directory: true);
        CheckPrivate(_keyPath, directory: false);
        byte[] key = ReadSmallFile(_keyPath, KeyBytes);
        if (key.Length != KeyBytes)
        {
            CryptographicOperations.ZeroMemory(key);
            throw new SecretStoreException($"The key {_keyPath} is damaged (it must be {KeyBytes} bytes). Restore it from a copy; secrets sealed with it cannot be read without it.");
        }

        return key;
    }

    private static void EnsurePrivateDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            string? parent = Path.GetDirectoryName(path);
            if (parent is not null && !Directory.Exists(parent))
            {
                Directory.CreateDirectory(parent); // an ordinary parent such as ~/.local/share
            }

            Directory.CreateDirectory(path, PrivateDirectory);
        }

        CheckPrivate(path, directory: true);
    }

    private static void CheckPrivate(string path, bool directory)
    {
        FileSystemInfo info = directory ? new DirectoryInfo(path) : new FileInfo(path);
        if (info.LinkTarget is not null)
        {
            throw new SecretStoreException($"{path} is a symbolic link. The store refuses links; use a real {(directory ? "directory" : "file")}.");
        }

        UnixFileMode mode = File.GetUnixFileMode(path);
        if ((mode & GroupOrOther) != 0)
        {
            string octal = Convert.ToString((int)mode & 0b111_111_111, 8);
            string fix = directory ? "chmod 700" : "chmod 600";
            throw new SecretStoreException($"{path} is accessible to other users (mode {octal}). Fix it with: {fix} '{path}'");
        }
    }

    private static byte[] ReadSmallFile(string path, int maxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > maxBytes)
        {
            throw new SecretStoreException($"{path} is larger than expected and was not read.");
        }

        byte[] bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private void WriteAtomically(string path, byte[] bytes)
    {
        // The new value is complete on disk before it replaces the old one: a reader sees the old
        // file or the new file, never a partial one. The temporary name never ends in ".secret".
        string temporary = Path.Combine(_secretsDirectory, "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = PrivateFile };
            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private static string XdgDirectory(string variable, string fallbackUnderHome)
    {
        string? value = Environment.GetEnvironmentVariable(variable);
        if (!string.IsNullOrEmpty(value) && Path.IsPathRooted(value))
        {
            return value;
        }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home))
        {
            throw new SecretStoreException("The home directory is not known (HOME is not set), so the secret store cannot be found.");
        }

        return Path.Combine(home, fallbackUnderHome);
    }
}
