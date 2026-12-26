using System.Runtime.InteropServices;
using System.Text.Json;

namespace BabaClips;

/// <summary>
/// The upload key, stored encrypted with Windows DPAPI so only this Windows user can read it. It never
/// goes in settings.json, which people share when asking for help.
/// </summary>
/// <param name="FriendCode">
/// Empty for the owner's key. A friend's key belongs to an AWS user named after their code, like "0a". Every
/// clip they share has an ID that starts with it, and AWS lets the key touch nothing else. See babaclips.yaml.
/// </param>
public sealed record AwsAccount(string AccessKeyId, string SecretAccessKey, string Bucket, string FriendCode = "")
{
    public bool IsFriend => !string.IsNullOrEmpty(FriendCode);

    /// <summary>What this key can count towards its limit: a friend's own videos, or the whole bucket.</summary>
    public string CountedPrefix => IsFriend ? $"v/{FriendCode}" : "";

    public int LimitGb(Settings settings) => IsFriend ? settings.FriendLimitGb : settings.StorageLimitGb;

    private static string FilePath => Path.Combine(Settings.DataFolder, "aws.dat");
    public static bool Exists => File.Exists(FilePath);

    public static AwsAccount Load() =>
        JsonSerializer.Deserialize<AwsAccount>(Protect(File.ReadAllBytes(FilePath), encrypt: false))
        ?? throw new InvalidDataException("The saved AWS key is unreadable. Connect AWS again.");

    public void Save()
    {
        Directory.CreateDirectory(Settings.DataFolder);
        File.WriteAllBytes(FilePath, Protect(JsonSerializer.SerializeToUtf8Bytes(this), encrypt: true));
    }

    /// <summary>Reads the file IAM offers under "Download .csv file", then checks that the key works.</summary>
    public static async Task<AwsAccount> FromCsvAsync(string path, CancellationToken cancel)
    {
        if (new FileInfo(path).Length > 1 << 20) throw new InvalidDataException(NoKey); // a video, for example
        var (id, secret) = ParseCsv(File.ReadAllText(path));
        var (accountId, user) = await new Aws(id, secret, "").WhoAmIAsync(cancel);
        var account = new AwsAccount(id, secret, $"babaclips-{accountId}", IsFriendCode(user) ? user : "");
        await new Aws(id, secret, account.Bucket).TotalBytesAsync(account.CountedPrefix, cancel);
        return account;
    }

    /// <summary>The app's own IDs never contain a zero, so a friend's can't be mistaken for the owner's.</summary>
    internal static bool IsFriendCode(string user) => user is ['0', >= 'a' and <= 'z'];

    internal static (string Id, string Secret) ParseCsv(string text)
    {
        foreach (var line in text.TrimStart('\uFEFF').Split('\n'))
        {
            var cells = line.Split(',').Select(c => c.Trim().Trim('"')).ToArray();
            var i = Array.FindIndex(cells, c => c.StartsWith("AKIA") && c.Length >= 16);
            if (i >= 0 && i + 1 < cells.Length && cells[i + 1].Length >= 40)
                return (cells[i], cells[i + 1]);
        }
        throw new InvalidDataException(NoKey);
    }

    private const string NoKey = "That file has no access key in it. Choose the .csv file you were sent, or downloaded from AWS.";

    /// <summary>For the installer's key page. Checks and saves the key as this Windows user, and says what's wrong if it can't.</summary>
    public static async Task<int> ConnectAsync(string path)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            (await FromCsvAsync(path, timeout.Token)).Save();
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine(Uploader.Explain(ex).ReplaceLineEndings(" "));
            return 1;
        }
    }

    // ---- DPAPI -----------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)] private struct Blob { public int Size; public nint Data; }

    [DllImport("crypt32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref Blob input, string? description, nint entropy, nint reserved, nint prompt, uint flags, out Blob output);

    [DllImport("crypt32", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref Blob input, nint description, nint entropy, nint reserved, nint prompt, uint flags, out Blob output);

    [DllImport("kernel32")] private static extern nint LocalFree(nint memory);

    private static byte[] Protect(byte[] data, bool encrypt)
    {
        const uint noUi = 1;
        var pinned = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            var input = new Blob { Size = data.Length, Data = pinned.AddrOfPinnedObject() };
            Blob output;
            var ok = encrypt
                ? CryptProtectData(ref input, "BabaClips", 0, 0, 0, noUi, out output)
                : CryptUnprotectData(ref input, 0, 0, 0, 0, noUi, out output);
            if (!ok)
                throw new InvalidDataException($"Windows couldn't {(encrypt ? "encrypt" : "decrypt")} the AWS key ({Marshal.GetLastWin32Error()}). Connect AWS again.");

            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, result.Length);
            LocalFree(output.Data);
            return result;
        }
        finally { pinned.Free(); }
    }
}
