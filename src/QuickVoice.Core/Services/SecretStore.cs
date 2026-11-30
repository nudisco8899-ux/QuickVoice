using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace QuickVoice.Core.Services;

/// <summary>
/// §3.6 API キーの安全な保管（Windows DPAPI: DataProtectionScope.CurrentUser）。
/// 平文の設定ファイルや WebView には API キーを一切渡さない。
/// </summary>
public sealed class SecretStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("QuickVoice.DPAPI.v1.SecretStore");
    private readonly string _secretsFilePath;
    private readonly object _sync = new();

    public SecretStore(string secretsFilePath)
    {
        _secretsFilePath = secretsFilePath;
    }

    public void SetSecret(string keyName, string? plainValue)
    {
        lock (_sync)
        {
            var dict = LoadRawUnsafe();
            if (string.IsNullOrWhiteSpace(plainValue))
            {
                dict.Remove(keyName);
            }
            else
            {
                byte[] plainBytes = Encoding.UTF8.GetBytes(plainValue.Trim());
                byte[] protectedBytes = ProtectedData.Protect(plainBytes, Entropy, DataProtectionScope.CurrentUser);
                Array.Clear(plainBytes, 0, plainBytes.Length);
                dict[keyName] = Convert.ToBase64String(protectedBytes);
            }
            SaveRawUnsafe(dict);
        }
    }

    public string? GetSecret(string keyName)
    {
        lock (_sync)
        {
            var dict = LoadRawUnsafe();
            if (!dict.TryGetValue(keyName, out string? b64) || string.IsNullOrWhiteSpace(b64))
                return null;

            try
            {
                byte[] protectedBytes = Convert.FromBase64String(b64);
                byte[] plainBytes = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
                string value = Encoding.UTF8.GetString(plainBytes);
                Array.Clear(plainBytes, 0, plainBytes.Length);
                return value;
            }
            catch
            {
                return null;
            }
        }
    }

    public bool HasSecret(string keyName) => !string.IsNullOrWhiteSpace(GetSecret(keyName));

    private Dictionary<string, string> LoadRawUnsafe()
    {
        try
        {
            if (File.Exists(_secretsFilePath))
            {
                string json = File.ReadAllText(_secretsFilePath);
                return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new();
            }
        }
        catch { }
        return new Dictionary<string, string>();
    }

    private void SaveRawUnsafe(Dictionary<string, string> dict)
    {
        string? dir = Path.GetDirectoryName(_secretsFilePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string json = JsonSerializer.Serialize(dict, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(_secretsFilePath, json);
    }
}
