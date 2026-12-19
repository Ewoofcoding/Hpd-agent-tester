using System.Runtime.InteropServices;

namespace Hpd.ComputerHarness.Probe.MacOS;

// Stage-1 bindings for macOS, hand-written for the spike. A generator over the
// HIServices AX*.h headers replaces this file later; the signatures follow
// AXUIElement.h / AXValue.h / AXError.h and CoreFoundation's CFBase.h.

internal enum AXError
{
    Success = 0,
    Failure = -25200,
    IllegalArgument = -25201,
    InvalidUIElement = -25202,
    InvalidUIElementObserver = -25203,
    CannotComplete = -25204,
    AttributeUnsupported = -25205,
    ActionUnsupported = -25206,
    NotificationUnsupported = -25207,
    NotImplemented = -25208,
    NotificationAlreadyRegistered = -25209,
    NotificationNotRegistered = -25210,
    APIDisabled = -25211,
    NoValue = -25212,
    ParameterizedAttributeUnsupported = -25213,
    NotEnoughPrecision = -25214,
}

internal static partial class HIServices
{
    private const string Lib = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";

    [LibraryImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] internal static partial bool AXIsProcessTrusted();
    [LibraryImport(Lib)] internal static partial nint AXUIElementCreateApplication(int pid);
    [LibraryImport(Lib)] internal static partial AXError AXUIElementCopyAttributeValue(nint element, nint attribute, out nint value);
    [LibraryImport(Lib)] internal static partial AXError AXUIElementCopyAttributeNames(nint element, out nint names);
    [LibraryImport(Lib)] internal static partial AXError AXUIElementCopyActionNames(nint element, out nint names);
    [LibraryImport(Lib)] internal static partial AXError AXUIElementIsAttributeSettable(nint element, nint attribute, [MarshalAs(UnmanagedType.U1)] out bool settable);
    [LibraryImport(Lib)] internal static partial AXError AXUIElementSetMessagingTimeout(nint element, float timeoutSeconds);
}

internal static unsafe partial class CF
{
    private const string Lib = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint kCFStringEncodingUTF8 = 0x08000100;
    private const int kCFNumberDoubleType = 13;

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] private static partial nint CFStringCreateWithCString(nint alloc, string cStr, uint encoding);
    [LibraryImport(Lib)] private static partial nint CFStringGetLength(nint s);
    [LibraryImport(Lib)] private static partial nint CFStringGetMaximumSizeForEncoding(nint length, uint encoding);
    [LibraryImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] private static partial bool CFStringGetCString(nint s, byte* buffer, nint size, uint encoding);
    [LibraryImport(Lib)] internal static partial nuint CFGetTypeID(nint cf);
    [LibraryImport(Lib)] internal static partial nuint CFStringGetTypeID();
    [LibraryImport(Lib)] internal static partial nuint CFArrayGetTypeID();
    [LibraryImport(Lib)] internal static partial nuint CFBooleanGetTypeID();
    [LibraryImport(Lib)] internal static partial nuint CFNumberGetTypeID();
    [LibraryImport(Lib)] internal static partial nint CFArrayGetCount(nint array);
    [LibraryImport(Lib)] internal static partial nint CFArrayGetValueAtIndex(nint array, nint index);
    [LibraryImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] internal static partial bool CFBooleanGetValue(nint boolean);
    [LibraryImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] private static partial bool CFNumberGetValue(nint number, int type, double* value);
    [LibraryImport(Lib)] internal static partial nint CFRetain(nint cf);
    [LibraryImport(Lib)] internal static partial void CFRelease(nint cf);

    private static readonly Dictionary<string, nint> Interned = new();

    /// <summary>A CFString for an attribute name, created once and kept for the process lifetime.</summary>
    internal static nint Str(string s)
    {
        lock (Interned)
        {
            if (!Interned.TryGetValue(s, out var cf)) Interned[s] = cf = CFStringCreateWithCString(0, s, kCFStringEncodingUTF8);
            return cf;
        }
    }

    internal static string? ToStr(nint s)
    {
        if (s == 0 || CFGetTypeID(s) != CFStringGetTypeID()) return null;
        var size = CFStringGetMaximumSizeForEncoding(CFStringGetLength(s), kCFStringEncodingUTF8) + 1;
        var buf = new byte[size];
        fixed (byte* p = buf)
        {
            if (!CFStringGetCString(s, p, size, kCFStringEncodingUTF8)) return null;
        }
        return System.Text.Encoding.UTF8.GetString(buf, 0, Array.IndexOf(buf, (byte)0) is var n and >= 0 ? n : buf.Length);
    }

    internal static double? ToDouble(nint n)
    {
        if (n == 0 || CFGetTypeID(n) != CFNumberGetTypeID()) return null;
        double v;
        return CFNumberGetValue(n, kCFNumberDoubleType, &v) ? v : null;
    }

    internal static List<string> ToStringList(nint array)
    {
        var list = new List<string>();
        if (array == 0 || CFGetTypeID(array) != CFArrayGetTypeID()) return list;
        var n = CFArrayGetCount(array);
        for (nint i = 0; i < n; i++) if (ToStr(CFArrayGetValueAtIndex(array, i)) is { } s) list.Add(s);
        return list;
    }
}
