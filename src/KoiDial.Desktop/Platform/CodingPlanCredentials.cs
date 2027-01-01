using System.Runtime.InteropServices;
using System.Text;
using KoiDial.Platform;

namespace KoiDial;

// OS-owned per-user generic passwords. Settings contain local account metadata only.
internal static class CodingPlanCredentials
{
    private const string Service = "KoiDial.CodingPlan";
    private const string Sec = "/System/Library/Frameworks/Security.framework/Security";
    private const string CF = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    public static string? Get(string id)
    {
        if (!CodingPlanAccount.IsCredentialId(id)) throw new ArgumentException("无效的账号 ID");
        return OperatingSystem.IsMacOS() ? Mac(id, null, false) :
            OperatingSystem.IsWindows() ? WinGet(id) : throw new PlatformNotSupportedException();
    }
    public static void Set(string id, string? key)
    {
        if (!CodingPlanAccount.IsCredentialId(id) ||
            key is not null && (key.Length is 0 or > 2048 || key.Any(c => c < '!' || c > '~')))
            throw new ArgumentException("无效的供应商或订阅 Key");
        if (OperatingSystem.IsMacOS()) Mac(id, key, true);
        else if (OperatingSystem.IsWindows()) WinSet(id, key);
        else throw new PlatformNotSupportedException();
    }
    private static string? Mac(string id, string? key, bool write)
    {
        var a = Encoding.UTF8.GetBytes(id);
        var s = Encoding.UTF8.GetBytes(Service);
        var err = SecKeychainFindGenericPassword(0, (uint)s.Length, s, (uint)a.Length, a, out var size, out var data, out var item);
        try
        {
            const int Missing = -25300;
            if (err != 0 && err != Missing) throw new InvalidOperationException($"钥匙串错误 {err}");
            if (!write) return err == Missing ? null : Marshal.PtrToStringUTF8(data, checked((int)size));
            if (key is null) err = err == Missing ? 0 : SecKeychainItemDelete(item);
            else
            {
                var bytes = Encoding.UTF8.GetBytes(key);
                try { err = err == Missing
                    ? SecKeychainAddGenericPassword(0, (uint)s.Length, s, (uint)a.Length, a, (uint)bytes.Length, bytes, 0)
                    : SecKeychainItemModifyAttributesAndData(item, 0, (uint)bytes.Length, bytes); }
                finally { Array.Clear(bytes); }
            }
            if (err != 0) throw new InvalidOperationException($"钥匙串错误 {err}");
            return null;
        }
        finally { if (data != 0) SecKeychainItemFreeContent(0, data); if (item != 0) CFRelease(item); }
    }
    [DllImport(Sec)] private static extern int SecKeychainFindGenericPassword(nint k, uint sl, byte[] service, uint al, byte[] account, out uint len, out nint data, out nint item);
    [DllImport(Sec)] private static extern int SecKeychainAddGenericPassword(nint k, uint sl, byte[] service, uint al, byte[] account, uint len, byte[] data, nint item);
    [DllImport(Sec)] private static extern int SecKeychainItemModifyAttributesAndData(nint item, nint attrs, uint len, byte[] data);
    [DllImport(Sec)] private static extern int SecKeychainItemFreeContent(nint attrs, nint data);
    [DllImport(Sec)] private static extern int SecKeychainItemDelete(nint item);
    [DllImport(CF)] private static extern void CFRelease(nint obj);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Cred {
        public uint Flags, Type; public string? Target, Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint Size; public nint Blob; public uint Persist, AttrCount;
        public nint Attributes; public string? Alias, User;
    }
    private static string? WinGet(string id)
    {
        if (!CredReadW(Service + "/" + id, 1, 0, out var ptr))
        {
            int err = Marshal.GetLastWin32Error();
            if (err == 1168) return null;
            throw new InvalidOperationException($"凭据管理器错误 {err}");
        }
        try { var c = Marshal.PtrToStructure<Cred>(ptr); return Marshal.PtrToStringUTF8(c.Blob, checked((int)c.Size)); }
        finally { CredFree(ptr); }
    }
    private static void WinSet(string id, string? key)
    {
        var name = Service + "/" + id;
        if (key is null) {
            if (!CredDeleteW(name, 1, 0) && Marshal.GetLastWin32Error() != 1168) throw new InvalidOperationException("无法移除本机凭据");
            return;
        }
        var bytes = Encoding.UTF8.GetBytes(key);
        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var c = new Cred { Type = 1, Target = name, Size = (uint)bytes.Length, Blob = handle.AddrOfPinnedObject(), Persist = 2, User = id };
            if (!CredWriteW(ref c, 0)) throw new InvalidOperationException($"凭据管理器错误 {Marshal.GetLastWin32Error()}");
        }
        finally { Array.Clear(bytes); handle.Free(); }
    }
    [DllImport("advapi32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] private static extern bool CredReadW(string name, uint type, uint flags, out nint ptr);
    [DllImport("advapi32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] private static extern bool CredWriteW(ref Cred cred, uint flags);
    [DllImport("advapi32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] private static extern bool CredDeleteW(string name, uint type, uint flags);
    [DllImport("advapi32")] private static extern void CredFree(nint ptr);
}
