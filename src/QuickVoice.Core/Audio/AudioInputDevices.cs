using NAudio.CoreAudioApi;

namespace QuickVoice.Core.Audio;

public sealed record AudioInputDeviceInfo(string Id, string FriendlyName);

public sealed record AudioInputDeviceResolution(string? DeviceId, bool FellBackToDefault);

/// <summary>
/// 利用可能な録音入力デバイス（Capture エンドポイント）の列挙と選択解決を行う。
/// </summary>
public static class AudioInputDevices
{
    /// <summary>
    /// 現在 Active なキャプチャデバイス一覧を都度列挙して返す（キャッシュしない）。
    /// 列挙時の例外は握りつぶし、空リストを返す。
    /// </summary>
    public static IReadOnlyList<AudioInputDeviceInfo> ListActive()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var endpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
            var list = new List<AudioInputDeviceInfo>(endpoints.Count);
            foreach (MMDevice dev in endpoints)
            {
                using (dev)
                {
                    try
                    {
                        string id = dev.ID ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(id))
                            continue;
                        string name = dev.FriendlyName ?? id;
                        list.Add(new AudioInputDeviceInfo(id, name));
                    }
                    catch
                    {
                        // 個別デバイスのプロパティ取得失敗はスキップする
                    }
                }
            }
            return list;
        }
        catch
        {
            return Array.Empty<AudioInputDeviceInfo>();
        }
    }

    /// <summary>
    /// アクティブ一覧と保存済みの ID / 名前から、実際に使用するデバイス ID を解決する純粋関数。
    /// </summary>
    public static AudioInputDeviceResolution Resolve(
        IReadOnlyList<AudioInputDeviceInfo>? active,
        string? preferredId,
        string? preferredName)
    {
        // 1. preferredId が空なら既定（フォールバックではない）
        if (string.IsNullOrWhiteSpace(preferredId))
            return new AudioInputDeviceResolution(DeviceId: null, FellBackToDefault: false);

        if (active == null || active.Count == 0)
            return new AudioInputDeviceResolution(DeviceId: null, FellBackToDefault: true);

        // 2. ID が一致するものがあればそれを使う
        foreach (AudioInputDeviceInfo device in active)
        {
            if (string.Equals(device.Id, preferredId, StringComparison.OrdinalIgnoreCase))
                return new AudioInputDeviceResolution(DeviceId: device.Id, FellBackToDefault: false);
        }

        // 3. FriendlyName が完全に一致するデバイスがちょうど1つだけあれば救済する
        if (!string.IsNullOrWhiteSpace(preferredName))
        {
            AudioInputDeviceInfo? nameMatch = null;
            int matchCount = 0;
            foreach (AudioInputDeviceInfo device in active)
            {
                if (string.Equals(device.FriendlyName, preferredName, StringComparison.Ordinal))
                {
                    nameMatch = device;
                    matchCount++;
                    if (matchCount > 1)
                        break;
                }
            }

            if (matchCount == 1 && nameMatch != null)
                return new AudioInputDeviceResolution(DeviceId: nameMatch.Id, FellBackToDefault: false);
        }

        // 4. どれにも当たらなければ既定を使い、フォールバックありとする
        return new AudioInputDeviceResolution(DeviceId: null, FellBackToDefault: true);
    }

    /// <summary>
    /// 指定マイク未接続で既定マイクへフォールバックした際の録音中通知文言を生成する。
    /// </summary>
    public static string FormatFallbackNotice(string? requestedDeviceName, string? actualDeviceName)
    {
        string missing = string.IsNullOrWhiteSpace(requestedDeviceName) ? "指定されたマイク" : requestedDeviceName.Trim();
        string actual = actualDeviceName?.Trim() ?? string.Empty;
        return !string.IsNullOrEmpty(actual)
            ? $"「{missing}」が未接続のため「{actual}」で録音中"
            : $"「{missing}」が未接続のため既定のマイクで録音中";
    }
}
