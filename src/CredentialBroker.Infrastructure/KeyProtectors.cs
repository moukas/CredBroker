using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using CredentialBroker.Core;

namespace CredentialBroker.Infrastructure;

public static class PlatformKeyProtectorFactory
{
    public static IKeyProtector Create(string home)
    {
        var requested = (Environment.GetEnvironmentVariable("CB_KEY_PROTECTOR") ?? "auto").Trim().ToLowerInvariant();
        var passphrase = Environment.GetEnvironmentVariable("CB_VAULT_PASSPHRASE");

        if (requested == "passphrase")
        {
            if (string.IsNullOrEmpty(passphrase))
                throw new InvalidOperationException("CB_KEY_PROTECTOR=passphrase requires CB_VAULT_PASSPHRASE.");
            return new PassphraseKeyProtector(passphrase, Path.Combine(home, "vault", "passphrase.salt"));
        }

        if ((requested is "auto" or "dpapi") && OperatingSystem.IsWindows())
            return new DpapiKeyProtector();

        if ((requested is "auto" or "keychain") && OperatingSystem.IsMacOS())
        {
            var vaultId = GetOrCreateVaultId(home);
            return new ExternalWrappingKeyProtector(
                "macos-keychain",
                new MacOsKeychainWrappingKeyStore("CredentialBroker", $"vault-master-wrapper:{vaultId}"));
        }

        if ((requested is "auto" or "secret-service") && OperatingSystem.IsLinux() && CommandExists("secret-tool"))
        {
            var vaultId = GetOrCreateVaultId(home);
            return new ExternalWrappingKeyProtector(
                "linux-secret-service",
                new LinuxSecretServiceWrappingKeyStore("CredentialBroker", $"vault-master-wrapper:{vaultId}"));
        }

        if (requested == "auto" && !string.IsNullOrEmpty(passphrase))
            return new PassphraseKeyProtector(passphrase, Path.Combine(home, "vault", "passphrase.salt"));

        throw new PlatformNotSupportedException(
            $"Key protector '{requested}' is unavailable. Windows supports dpapi; macOS supports keychain; " +
            "Linux supports Secret Service via 'secret-tool'. For headless hosts, set CB_KEY_PROTECTOR=passphrase and inject CB_VAULT_PASSPHRASE from a protected runtime secret.");
    }


    private static string GetOrCreateVaultId(string home)
    {
        var vaultDirectory = Path.Combine(home, "vault");
        Directory.CreateDirectory(vaultDirectory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(vaultDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var path = Path.Combine(vaultDirectory, "vault.id");
        if (File.Exists(path))
        {
            var existing = File.ReadAllText(path).Trim();
            if (Guid.TryParse(existing, out var parsed))
                return parsed.ToString("N");
            throw new InvalidDataException("Invalid vault.id file.");
        }

        var id = Guid.NewGuid().ToString("N");
        try
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true);
            writer.Write(id + "\n");
            writer.Flush();
            stream.Flush(flushToDisk: true);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return id;
        }
        catch (IOException) when (File.Exists(path))
        {
            var existing = File.ReadAllText(path).Trim();
            if (Guid.TryParse(existing, out var parsed))
                return parsed.ToString("N");
            throw new InvalidDataException("Invalid vault.id file.");
        }
    }

    private static bool CommandExists(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, name);
            if (File.Exists(candidate))
                return true;
        }
        return false;
    }
}

public sealed class DpapiKeyProtector : IKeyProtector
{
    public string Name => "windows-dpapi-current-user";
    public byte[] Protect(ReadOnlySpan<byte> plaintext) => WindowsDpapi.Transform(plaintext.ToArray(), protect: true);
    public byte[] Unprotect(ReadOnlySpan<byte> protectedData) => WindowsDpapi.Transform(protectedData.ToArray(), protect: false);
}

internal static class WindowsDpapi
{
    private const uint CryptProtectUiForbidden = 0x1;

    public static byte[] Transform(byte[] input, bool protect)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("DPAPI is available only on Windows.");

        var inputBlob = new DataBlob();
        var outputBlob = new DataBlob();
        try
        {
            inputBlob.cbData = input.Length;
            inputBlob.pbData = Marshal.AllocHGlobal(input.Length);
            Marshal.Copy(input, 0, inputBlob.pbData, input.Length);

            bool ok = protect
                ? CryptProtectData(ref inputBlob, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outputBlob)
                : CryptUnprotectData(ref inputBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outputBlob);

            if (!ok)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            var result = new byte[outputBlob.cbData];
            Marshal.Copy(outputBlob.pbData, result, 0, outputBlob.cbData);
            return result;
        }
        finally
        {
            if (inputBlob.pbData != IntPtr.Zero)
                Marshal.FreeHGlobal(inputBlob.pbData);
            if (outputBlob.pbData != IntPtr.Zero)
                LocalFree(outputBlob.pbData);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob { public int cbData; public IntPtr pbData; }

    [DllImport("Crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob pDataIn, string? szDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, uint dwFlags, out DataBlob pDataOut);

    [DllImport("Crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, uint dwFlags, out DataBlob pDataOut);

    [DllImport("Kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
}

internal interface IWrappingKeyStore
{
    byte[] GetOrCreate();
}

internal sealed class ExternalWrappingKeyProtector : IKeyProtector
{
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("CBKP2");
    private readonly IWrappingKeyStore _store;
    public string Name { get; }

    public ExternalWrappingKeyProtector(string name, IWrappingKeyStore store)
    {
        Name = name;
        _store = store;
    }

    public byte[] Protect(ReadOnlySpan<byte> plaintext)
    {
        var key = _store.GetOrCreate();
        try { return AeadEnvelope.Encrypt(key, plaintext, Magic); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public byte[] Unprotect(ReadOnlySpan<byte> protectedData)
    {
        var key = _store.GetOrCreate();
        try { return AeadEnvelope.Decrypt(key, protectedData, Magic); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}

internal sealed class PassphraseKeyProtector : IKeyProtector
{
    private readonly string _passphrase;
    private readonly string _saltPath;
    public string Name => "passphrase-pbkdf2-sha256";

    public PassphraseKeyProtector(string passphrase, string saltPath)
    {
        _passphrase = passphrase;
        _saltPath = saltPath;
    }

    public byte[] Protect(ReadOnlySpan<byte> plaintext)
    {
        var key = DeriveKey();
        try { return AeadEnvelope.Encrypt(key, plaintext, Encoding.ASCII.GetBytes("CBPASS2")); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public byte[] Unprotect(ReadOnlySpan<byte> protectedData)
    {
        var key = DeriveKey();
        try { return AeadEnvelope.Decrypt(key, protectedData, Encoding.ASCII.GetBytes("CBPASS2")); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private byte[] DeriveKey()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_saltPath)!);
        byte[] salt;
        if (File.Exists(_saltPath))
            salt = File.ReadAllBytes(_saltPath);
        else
        {
            salt = RandomNumberGenerator.GetBytes(16);
            File.WriteAllBytes(_saltPath, salt);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(_saltPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return Rfc2898DeriveBytes.Pbkdf2(_passphrase, salt, 600_000, HashAlgorithmName.SHA256, 32);
    }
}

internal static class AeadEnvelope
{
    public static byte[] Encrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> aad)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
        var result = new byte[nonce.Length + tag.Length + ciphertext.Length];
        nonce.CopyTo(result.AsSpan(0, nonce.Length));
        tag.CopyTo(result.AsSpan(nonce.Length, tag.Length));
        ciphertext.CopyTo(result.AsSpan(nonce.Length + tag.Length));
        return result;
    }

    public static byte[] Decrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> envelope, ReadOnlySpan<byte> aad)
    {
        if (envelope.Length < 28)
            throw new CryptographicException("Invalid key-protection envelope.");
        var nonce = envelope[..12];
        var tag = envelope.Slice(12, 16);
        var ciphertext = envelope[28..];
        var plaintext = new byte[ciphertext.Length];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
        return plaintext;
    }
}

internal sealed class MacOsKeychainWrappingKeyStore : IWrappingKeyStore
{
    private const int ErrSecSuccess = 0;
    private const int ErrSecItemNotFound = -25300;
    private readonly byte[] _service;
    private readonly byte[] _account;

    public MacOsKeychainWrappingKeyStore(string service, string account)
    {
        _service = Encoding.UTF8.GetBytes(service);
        _account = Encoding.UTF8.GetBytes(account);
    }

    public byte[] GetOrCreate()
    {
        var status = SecKeychainFindGenericPassword(
            IntPtr.Zero,
            (uint)_service.Length, _service,
            (uint)_account.Length, _account,
            out var passwordLength,
            out var passwordData,
            out var itemRef);

        if (status == ErrSecSuccess)
        {
            try
            {
                var result = new byte[passwordLength];
                Marshal.Copy(passwordData, result, 0, checked((int)passwordLength));
                return result;
            }
            finally
            {
                SecKeychainItemFreeContent(IntPtr.Zero, passwordData);
                if (itemRef != IntPtr.Zero) CFRelease(itemRef);
            }
        }

        if (status != ErrSecItemNotFound)
            throw new InvalidOperationException($"macOS Keychain lookup failed with OSStatus {status}.");

        var key = RandomNumberGenerator.GetBytes(32);
        status = SecKeychainAddGenericPassword(
            IntPtr.Zero,
            (uint)_service.Length, _service,
            (uint)_account.Length, _account,
            (uint)key.Length, key,
            out itemRef);

        if (itemRef != IntPtr.Zero) CFRelease(itemRef);
        if (status != ErrSecSuccess)
        {
            CryptographicOperations.ZeroMemory(key);
            throw new InvalidOperationException($"macOS Keychain write failed with OSStatus {status}.");
        }

        return key;
    }

    [DllImport("/System/Library/Frameworks/Security.framework/Security")]
    private static extern int SecKeychainFindGenericPassword(
        IntPtr keychainOrArray,
        uint serviceNameLength, byte[] serviceName,
        uint accountNameLength, byte[] accountName,
        out uint passwordLength,
        out IntPtr passwordData,
        out IntPtr itemRef);

    [DllImport("/System/Library/Frameworks/Security.framework/Security")]
    private static extern int SecKeychainAddGenericPassword(
        IntPtr keychain,
        uint serviceNameLength, byte[] serviceName,
        uint accountNameLength, byte[] accountName,
        uint passwordLength, byte[] passwordData,
        out IntPtr itemRef);

    [DllImport("/System/Library/Frameworks/Security.framework/Security")]
    private static extern int SecKeychainItemFreeContent(IntPtr attrList, IntPtr data);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern void CFRelease(IntPtr cf);
}

internal sealed class LinuxSecretServiceWrappingKeyStore : IWrappingKeyStore
{
    private readonly string _service;
    private readonly string _account;
    public LinuxSecretServiceWrappingKeyStore(string service, string account) { _service = service; _account = account; }

    public byte[] GetOrCreate()
    {
        var read = CommandRunner.Run("secret-tool", ["lookup", "service", _service, "account", _account], null, allowFailure: true);
        if (read.ExitCode == 0 && !string.IsNullOrWhiteSpace(read.Stdout))
            return Convert.FromBase64String(read.Stdout.Trim());

        var key = RandomNumberGenerator.GetBytes(32);
        var encoded = Convert.ToBase64String(key);
        var put = CommandRunner.Run("secret-tool", ["store", "--label=Credential Broker vault key", "service", _service, "account", _account], encoded + "\n", allowFailure: false);
        if (put.ExitCode != 0) throw new InvalidOperationException(put.Stderr);
        return key;
    }
}

internal sealed record CommandResult(int ExitCode, string Stdout, string Stderr);

internal static class CommandRunner
{
    public static CommandResult Run(string fileName, IReadOnlyList<string> args, string? stdin, bool allowFailure)
    {
    var psi = new ProcessStartInfo(fileName)
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        RedirectStandardInput = stdin is not null,
        CreateNoWindow = true
    };
    foreach (var arg in args) psi.ArgumentList.Add(arg);
    using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start '{fileName}'.");
    if (stdin is not null) { p.StandardInput.Write(stdin); p.StandardInput.Close(); }
    var stdout = p.StandardOutput.ReadToEnd();
    var stderr = p.StandardError.ReadToEnd();
    p.WaitForExit();
    if (!allowFailure && p.ExitCode != 0)
        throw new InvalidOperationException($"{fileName} failed: {stderr.Trim()}");
    return new CommandResult(p.ExitCode, stdout, stderr);
}
}
