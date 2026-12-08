using System.Runtime.InteropServices;
using System.Text;

namespace Hyperion.Windows;

internal static class WindowsInstallerTrust
{
    internal const string UpgradeCode = "{D75C847C-C5AA-5E77-BC1F-24495C372245}";
    internal static void RequireIdentity(string file, string version, string product)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var name = product switch { "neptune-windows" => "Neptune Windows", "hyperion-windows" => "Hyperion Windows", _ => throw new InvalidDataException("Unknown MSI product.") };
        if (!string.Equals(ReadProperty(file, "UpgradeCode"), UpgradeCode, StringComparison.OrdinalIgnoreCase)
            || ReadProperty(file, "ProductVersion") != version || ReadProperty(file, "ProductName") != name)
            throw new InvalidDataException("Signed MSI upgrade family, product or version does not match the selected release.");
    }
    private static string ReadProperty(string file, string property)
    {
        if (MsiOpenDatabase(Path.GetFullPath(file), IntPtr.Zero, out var database) != 0) throw new InvalidDataException("Cannot inspect MSI identity read-only.");
        try
        {
            if (MsiDatabaseOpenView(database, $"SELECT `Value` FROM `Property` WHERE `Property` = '{property}'", out var view) != 0) throw new InvalidDataException("MSI identity property is unavailable.");
            try
            {
                if (MsiViewExecute(view, 0) != 0 || MsiViewFetch(view, out var record) != 0) throw new InvalidDataException("MSI identity property is missing.");
                try
                {
                    var value = new StringBuilder(4097); uint length = 4096;
                    if (MsiRecordGetString(record, 1, value, ref length) != 0) throw new InvalidDataException("MSI identity property exceeds its bound.");
                    return value.ToString();
                }
                finally { _ = MsiCloseHandle(record); }
            }
            finally { _ = MsiCloseHandle(view); }
        }
        finally { _ = MsiCloseHandle(database); }
    }
    [DllImport("msi.dll", EntryPoint="MsiOpenDatabaseW", CharSet=CharSet.Unicode, ExactSpelling=true)]
    private static extern uint MsiOpenDatabase(string path, IntPtr persist, out uint database);
    [DllImport("msi.dll", EntryPoint="MsiDatabaseOpenViewW", CharSet=CharSet.Unicode, ExactSpelling=true)]
    private static extern uint MsiDatabaseOpenView(uint database, string query, out uint view);
    [DllImport("msi.dll", ExactSpelling=true)]
    private static extern uint MsiViewExecute(uint view, uint record);
    [DllImport("msi.dll", ExactSpelling=true)]
    private static extern uint MsiViewFetch(uint view, out uint record);
    [DllImport("msi.dll", EntryPoint="MsiRecordGetStringW", CharSet=CharSet.Unicode, ExactSpelling=true)]
    private static extern uint MsiRecordGetString(uint record, uint field, StringBuilder value, ref uint length);
    [DllImport("msi.dll", ExactSpelling=true)]
    private static extern uint MsiCloseHandle(uint handle);
    // OS Authenticode verification is independent from the signed bundle hash.
    internal static void RequireTrusted(string file)
    {
        var result=Verify(file);if(result!=0)throw new InvalidDataException(FailureMessage(result));
    }
    internal static int Verify(string file)
        =>Verify(file,false,out _);
    internal static byte[] PublisherCertificate(string file)
    {
        var result=Verify(file,true,out var certificate);
        if(result!=0&&unchecked((uint)result)!=0x800B0109)throw new InvalidDataException(FailureMessage(result));
        return certificate??throw new InvalidDataException("Windows did not return the verified signing certificate.");
    }
    private static int Verify(string file,bool readCertificate,out byte[]? certificate)
    {
        certificate=null;
        if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException();
        var info=new FileInfoData{Size=(uint)Marshal.SizeOf<FileInfoData>(),Path=Path.GetFullPath(file),File=IntPtr.Zero,Subject=IntPtr.Zero};
        var pointer=Marshal.AllocHGlobal(Marshal.SizeOf<FileInfoData>());
        try
        {
            Marshal.StructureToPtr(info,pointer,false);
            var data=new TrustData{Size=(uint)Marshal.SizeOf<TrustData>(),Ui=2,Revocation=1,Choice=1,File=pointer,StateAction=1,Flags=0x80,Policy=IntPtr.Zero,Sip=IntPtr.Zero,State=IntPtr.Zero,Url=IntPtr.Zero,UiContext=0,SignatureSettings=IntPtr.Zero};
            var action=new Guid("00aac56b-cd44-11d0-8cc2-00c04fc295ee");
            try
            {
                var result=WinVerifyTrust(new IntPtr(-1),ref action,ref data);
                if(readCertificate&&(result==0||unchecked((uint)result)==0x800B0109))certificate=ReadProviderCertificate(data.State);
                return result;
            }
            finally{data.StateAction=2;_=WinVerifyTrust(new IntPtr(-1),ref action,ref data);}
        }
        finally{Marshal.DestroyStructure<FileInfoData>(pointer);Marshal.FreeHGlobal(pointer);}
    }
    private static byte[] ReadProviderCertificate(IntPtr state)
    {
        var provider=WTHelperProvDataFromStateData(state);
        if(provider==IntPtr.Zero)throw new InvalidDataException("Windows signature provider state is missing.");
        var signerPointer=WTHelperGetProvSignerFromChain(provider,0,false,0);
        if(signerPointer==IntPtr.Zero)throw new InvalidDataException("Windows signature signer is missing.");
        var signer=Marshal.PtrToStructure<ProviderSigner>(signerPointer);
        if(signer.Size<Marshal.SizeOf<ProviderSigner>()||signer.Count is <1 or >64||signer.Chain==IntPtr.Zero)throw new InvalidDataException("Invalid Windows signer chain.");
        var leaf=Marshal.PtrToStructure<ProviderCertificate>(signer.Chain);
        if(leaf.Size<Marshal.SizeOf<ProviderCertificate>()||leaf.Certificate==IntPtr.Zero)throw new InvalidDataException("Missing signing certificate.");
        var cert=Marshal.PtrToStructure<CertificateContext>(leaf.Certificate);
        if(cert.Length is <64 or >16384||cert.Bytes==IntPtr.Zero)throw new InvalidDataException("Signing certificate exceeds its bounds.");
        var bytes=new byte[cert.Length];Marshal.Copy(cert.Bytes,bytes,0,bytes.Length);return bytes;
    }
    [StructLayout(LayoutKind.Sequential)]private struct ProviderSigner{internal uint Size;internal System.Runtime.InteropServices.ComTypes.FILETIME Verified;internal uint Count;internal IntPtr Chain;}
    [StructLayout(LayoutKind.Sequential)]private struct ProviderCertificate{internal uint Size;internal IntPtr Certificate;}
    [StructLayout(LayoutKind.Sequential)]private struct CertificateContext{internal uint Encoding;internal IntPtr Bytes;internal uint Length;}
    [DllImport("wintrust.dll",ExactSpelling=true)]private static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);
    [DllImport("wintrust.dll",ExactSpelling=true)]private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider,uint signer,[MarshalAs(UnmanagedType.Bool)]bool counterSigner,uint counterSignerIndex);
    internal static string FailureMessage(int result)
    {
        var code=unchecked((uint)result);
        var detail=code switch
        {
            0x800B0109=>"The installer publisher is not trusted by this Windows user (CERT_E_UNTRUSTEDROOT). Use the verified publisher trust setup described in the release instructions, then retry.",
            0x800B0101=>"The installer signing certificate is expired or not yet valid (CERT_E_EXPIRED).",
            0x80096010=>"The installer contents do not match its Authenticode signature (TRUST_E_BAD_DIGEST). Do not install this file.",
            0x800B0100=>"The installer has no accepted Authenticode signature (TRUST_E_NOSIGNATURE).",
            0x800B010C=>"The installer signing certificate was revoked (CERT_E_REVOKED).",
            _=>"Windows rejected the installer Authenticode signature or certificate trust."
        };
        return detail+$" Windows trust code: 0x{code:X8}. Installation has not started; profiles and settings are retained.";
    }
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    private struct FileInfoData{internal uint Size;[MarshalAs(UnmanagedType.LPWStr)]internal string Path;internal IntPtr File,Subject;}
    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData{internal uint Size;internal IntPtr Policy,Sip;internal uint Ui,Revocation,Choice;internal IntPtr File;internal uint StateAction;internal IntPtr State,Url;internal uint Flags,UiContext;internal IntPtr SignatureSettings;}
    [DllImport("wintrust.dll",ExactSpelling=true,PreserveSig=true)]
    private static extern int WinVerifyTrust(IntPtr window,ref Guid action,ref TrustData data);
}
