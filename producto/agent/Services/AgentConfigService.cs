using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using PCRemote.Agent.Models;

namespace PCRemote.Agent.Services;

public class AgentConfigService
{
    private readonly object _lock = new();
    private readonly string _configDir;
    private readonly string _configPath;
    private AgentConfigData _data;

    public event Action? ConfigChanged;

    public AgentConfigService(string? customConfigDir = null)
    {
        _configDir = string.IsNullOrWhiteSpace(customConfigDir)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PCRemoteHub")
            : customConfigDir;
        Directory.CreateDirectory(_configDir);
        TryHardenDirectoryAcl(_configDir);
        _configPath = Path.Combine(_configDir, "config.json");
        _data = LoadOrCreate();
        TryHardenFileAcl(_configPath);
    }

    public static void TryHardenDirectoryAcl(string directoryPath)
    {
        try
        {
            var currentUser = WindowsIdentity.GetCurrent().User;
            if (currentUser is null) return;

            var dirInfo = new DirectoryInfo(directoryPath);
            if (!dirInfo.Exists) return;

            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var flags = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

            security.AddAccessRule(new FileSystemAccessRule(
                currentUser, FileSystemRights.FullControl, flags, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, flags, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, flags, PropagationFlags.None, AccessControlType.Allow));

            dirInfo.SetAccessControl(security);
        }
        catch
        {
            // Best-effort ACL hardening on NTFS volumes
        }
    }

    public static void TryHardenFileAcl(string filePath)
    {
        try
        {
            var currentUser = WindowsIdentity.GetCurrent().User;
            if (currentUser is null || !File.Exists(filePath)) return;

            var fileInfo = new FileInfo(filePath);
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            security.AddAccessRule(new FileSystemAccessRule(
                currentUser, FileSystemRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, AccessControlType.Allow));

            fileInfo.SetAccessControl(security);
        }
        catch
        {
            // Best-effort ACL hardening on NTFS volumes
        }
    }

    private AgentConfigData LoadOrCreate()
    {
        try
        {
            if (File.Exists(_configPath))
            {
                var json = File.ReadAllText(_configPath);
                var parsed = JsonSerializer.Deserialize<AgentConfigData>(json);
                if (parsed != null)
                {
                    var needsSave = false;
                    if (string.IsNullOrWhiteSpace(parsed.Token))
                    {
                        parsed.Token = GenerateSecureToken();
                        needsSave = true;
                    }
                    if (string.IsNullOrWhiteSpace(parsed.HostSecret))
                    {
                        parsed.HostSecret = GenerateHostSecret();
                        needsSave = true;
                    }
                    if (needsSave)
                    {
                        SaveInternal(parsed);
                    }
                    if (parsed.Port <= 0) parsed.Port = 5050;
                    return parsed;
                }
            }
        }
        catch
        {
            // Recreate clean config if corrupted
        }

        var fresh = new AgentConfigData
        {
            Token = GenerateSecureToken(),
            HostSecret = GenerateHostSecret(),
            Port = 5050,
            InitializedApps = false,
            SelectedApps = []
        };
        SaveInternal(fresh);
        return fresh;
    }

    private void SaveInternal(AgentConfigData data)
    {
        var json = JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
        var tempPath = _configPath + ".tmp";
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, _configPath, overwrite: true);
        TryHardenFileAcl(_configPath);
    }

    public string GetToken()
    {
        lock (_lock) return _data.Token;
    }

    public int GetPort()
    {
        lock (_lock) return _data.Port;
    }

    public bool ValidateToken(string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        var cleanCandidate = candidate.Trim().ToUpperInvariant();
        string expected;
        lock (_lock)
        {
            expected = (_data.Token ?? "").Trim().ToUpperInvariant();
        }
        if (expected.Length == 0) return false;

        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var candidateBytes = Encoding.UTF8.GetBytes(cleanCandidate);
        return CryptographicOperations.FixedTimeEquals(expectedBytes, candidateBytes);
    }

    public string RegenerateToken()
    {
        string newToken;
        lock (_lock)
        {
            newToken = GenerateSecureToken();
            _data.Token = newToken;
            _data.HostSecret = GenerateHostSecret();
            SaveInternal(_data);
        }
        ConfigChanged?.Invoke();
        return newToken;
    }

    public string GetPairingProofKey()
    {
        string hostSecret;
        string token;
        lock (_lock)
        {
            if (string.IsNullOrWhiteSpace(_data.HostSecret))
            {
                _data.HostSecret = GenerateHostSecret();
                SaveInternal(_data);
            }
            hostSecret = _data.HostSecret.Trim();
            token = (_data.Token ?? "").Trim().ToUpperInvariant();
        }

        var keyBytes = Encoding.UTF8.GetBytes(hostSecret);
        var msgBytes = Encoding.UTF8.GetBytes($"pcremote-dhcp-proof-v1:{token}");
        var derived = HMACSHA256.HashData(keyBytes, msgBytes);
        return Convert.ToHexString(derived).ToLowerInvariant();
    }

    public static bool IsValidChallengeNonce(string? nonce)
    {
        if (string.IsNullOrWhiteSpace(nonce)) return false;
        if (nonce.Length < 32 || nonce.Length > 128) return false;
        foreach (var ch in nonce)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch != '-' && ch != '_')
            {
                return false;
            }
        }
        return true;
    }

    public static string? ComputeDiscoveryProofForKey(string? proofKey, string? clientNonce)
    {
        if (string.IsNullOrWhiteSpace(proofKey) || !IsValidChallengeNonce(clientNonce))
        {
            return null;
        }

        var cleanKey = proofKey.Trim().ToLowerInvariant();
        if (cleanKey.Length != 64 || !cleanKey.All(Uri.IsHexDigit))
        {
            return null;
        }

        var keyBytes = Encoding.UTF8.GetBytes(cleanKey);
        var msgBytes = Encoding.UTF8.GetBytes($"pcremote-server-auth-v1:{clientNonce}");
        var mac = HMACSHA256.HashData(keyBytes, msgBytes);
        return Convert.ToHexString(mac).ToLowerInvariant();
    }

    public string? ComputeDiscoveryProof(string? clientNonce) =>
        IsValidChallengeNonce(clientNonce)
            ? ComputeDiscoveryProofForKey(GetPairingProofKey(), clientNonce)
            : null;

    public bool HasInitializedApps()
    {
        lock (_lock) return _data.InitializedApps;
    }

    public IReadOnlyList<SavedAppEntry> GetSelectedApps()
    {
        lock (_lock) return _data.SelectedApps.ToList();
    }

    public IReadOnlyList<SavedAppEntry> GetCustomApps()
    {
        lock (_lock) return (_data.CustomApps ?? []).ToList();
    }

    public IReadOnlyList<string> GetCustomScanFolders()
    {
        lock (_lock) return (_data.CustomScanFolders ?? []).ToList();
    }

    public void AddCustomScanFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return;
        var clean = folderPath.Trim().Trim('"');
        lock (_lock)
        {
            _data.CustomScanFolders ??= [];
            if (!_data.CustomScanFolders.Any(f => f.Equals(clean, StringComparison.OrdinalIgnoreCase)))
            {
                _data.CustomScanFolders.Add(clean);
                SaveInternal(_data);
            }
        }
        ConfigChanged?.Invoke();
    }

    public void AddCustomApp(SavedAppEntry app)
    {
        lock (_lock)
        {
            _data.CustomApps ??= [];
            _data.CustomApps.RemoveAll(a => a.Id.Equals(app.Id, StringComparison.OrdinalIgnoreCase));
            _data.CustomApps.Add(app);
            if (!_data.SelectedApps.Any(a => a.Id.Equals(app.Id, StringComparison.OrdinalIgnoreCase)))
            {
                _data.SelectedApps.Add(app);
            }
            SaveInternal(_data);
        }
        ConfigChanged?.Invoke();
    }

    public void SaveSelectedApps(IEnumerable<SavedAppEntry> apps)
    {
        lock (_lock)
        {
            _data.SelectedApps = apps.ToList();
            _data.InitializedApps = true;
            SaveInternal(_data);
        }
        ConfigChanged?.Invoke();
    }

    public static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false);
            return key?.GetValue("PCRemoteHub") is string val && !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static void SetAutoStart(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            if (enabled)
            {
                var exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "PCRemote.Agent.exe");
                key.SetValue("PCRemoteHub", $"\"{exePath}\"");
            }
            else
            {
                key.DeleteValue("PCRemoteHub", false);
            }
        }
        catch
        {
            // Ignore registry errors
        }
    }

    public static string GetPrimaryLanIp()
    {
        try
        {
            var interfaces = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n =>
                    n.OperationalStatus == OperationalStatus.Up &&
                    n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                    !n.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase) &&
                    !n.Description.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) &&
                    !n.Description.Contains("WSL", StringComparison.OrdinalIgnoreCase) &&
                    !n.Name.Contains("vEthernet", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Count > 0)
                .ToList();

            foreach (var nic in interfaces)
            {
                var ipv4 = nic.GetIPProperties().UnicastAddresses
                    .Select(u => u.Address)
                    .FirstOrDefault(a =>
                        a.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(a) &&
                        !a.ToString().StartsWith("169.254."));
                if (ipv4 != null) return ipv4.ToString();
            }
        }
        catch
        {
            // Fallback below
        }

        return "127.0.0.1";
    }

    private static string GenerateSecureToken()
    {
        // Exclude ambiguous chars like 0/O and 1/I for easy manual typing
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        Span<byte> bytes = stackalloc byte[6];
        RandomNumberGenerator.Fill(bytes);
        var result = new char[6];
        for (int i = 0; i < 6; i++)
        {
            result[i] = chars[bytes[i] % chars.Length];
        }
        return new string(result);
    }

    private static string GenerateHostSecret()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
