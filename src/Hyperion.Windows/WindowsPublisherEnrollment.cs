using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Diagnostics;

namespace Hyperion.Windows;

// A direct, explicit installer Finish action. No script shell, elevation,
// arbitrary certificate input, system store or profile writer is involved.
internal static class WindowsPublisherEnrollment
{
    internal const string Argument="--trust-update-publisher";
    internal const string VerifyArgument="--verify-update-publisher";
    internal const string PublisherSha256="B664B9E406083372765D9703D1C1E21D0A3B1EB4F6ABBBC2CD99D1F4F16982E5";
    internal static void ValidateCertificate(X509Certificate2 certificate,DateTimeOffset now)
    {
        if(Convert.ToHexString(SHA256.HashData(certificate.RawData))!=PublisherSha256)
            throw new InvalidDataException("Publisher setup refused a certificate outside the pinned Hyperion signing identity.");
        if(certificate.Subject!=certificate.Issuer||now.UtcDateTime<certificate.NotBefore.ToUniversalTime()||now.UtcDateTime>certificate.NotAfter.ToUniversalTime())
            throw new InvalidDataException("The pinned Hyperion publisher certificate is not currently valid.");
        var usage=certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().SelectMany(x=>x.EnhancedKeyUsages.Cast<Oid>());
        if(!usage.Any(x=>x.Value=="1.3.6.1.5.5.7.3.3"))throw new InvalidDataException("The pinned publisher has no code-signing usage.");
    }
    internal static void Enroll(string executable)
    {
        if(!OperatingSystem.IsWindows()||!Environment.UserInteractive)throw new InvalidOperationException("Publisher setup requires the interactive Windows user.");
        using var pinned=new FileStream(executable,FileMode.Open,FileAccess.Read,FileShare.Read);
        var status=WindowsInstallerTrust.Verify(executable);
        if(status!=0&&unchecked((uint)status)!=0x800B0109)throw new InvalidDataException(WindowsInstallerTrust.FailureMessage(status));
        using var certificate=X509CertificateLoader.LoadCertificate(WindowsInstallerTrust.PublisherCertificate(executable));
        ValidateCertificate(certificate,DateTimeOffset.UtcNow);
        if(status==0)return;
        using(var store=new X509Store(StoreName.Root,StoreLocation.CurrentUser))
        {store.Open(OpenFlags.ReadWrite);store.Add(certificate);}
        // Windows and a hosting certificate provider may retain a negative
        // chain/store snapshot after the user approves a new root. A fresh
        // process must prove normal OS trust; no trust errors are ignored.
        var start=new ProcessStartInfo(executable){UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden,WorkingDirectory=Path.GetDirectoryName(executable)!};
        start.ArgumentList.Add(VerifyArgument);
        using var verify=Process.Start(start)??throw new IOException("Could not start independent Windows publisher verification.");
        if(!verify.WaitForExit(30000))throw new IOException($"Publisher verification process {verify.Id} is still pending; retry setup after it exits.");
        if(verify.ExitCode!=0)throw new InvalidDataException("Windows has not accepted the publisher in a fresh verification process; automatic updates remain blocked.");
    }
    internal static void VerifyEnrolled(string executable)
    {
        WindowsInstallerTrust.RequireTrusted(executable);
        using var certificate=X509CertificateLoader.LoadCertificate(WindowsInstallerTrust.PublisherCertificate(executable));
        ValidateCertificate(certificate,DateTimeOffset.UtcNow);
    }
}
