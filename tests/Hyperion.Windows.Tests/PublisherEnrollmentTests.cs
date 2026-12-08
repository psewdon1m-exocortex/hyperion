using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Hyperion.Windows;
using Xunit;

namespace Hyperion.Windows.Tests;

public sealed class PublisherEnrollmentTests
{
    [Fact]
    public void AMatchingDisplayNameNeverAuthorizesAnotherSigningKey()
    {
        using var key=RSA.Create(2048);
        var request=new CertificateRequest("CN=Exocortex Neptune self-signed publisher",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection{new("1.3.6.1.5.5.7.3.3")},false));
        using var certificate=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddDays(1));
        Assert.Throws<InvalidDataException>(()=>WindowsPublisherEnrollment.ValidateCertificate(certificate,DateTimeOffset.UtcNow));
    }
    [Fact]
    public void UnsignedInputIsRejectedBeforeAnyPublisherEnrollment()
    {
        var file=Path.Combine(Path.GetTempPath(),"hyperion-unsigned-publisher-"+Guid.NewGuid().ToString("N")+".exe");
        try
        {
            File.WriteAllText(file,"not a signed executable");
            Assert.Throws<InvalidDataException>(()=>WindowsInstallerTrust.PublisherCertificate(file));
            if(Environment.UserInteractive)Assert.Throws<InvalidDataException>(()=>WindowsPublisherEnrollment.Enroll(file));
            else Assert.Throws<InvalidOperationException>(()=>WindowsPublisherEnrollment.Enroll(file));
        }
        finally{if(File.Exists(file))File.Delete(file);}
    }
    [Fact]
    public void ActualWindowsSignatureYieldsItsPublicCertificateThroughTheTrustProvider()
    {
        var published=Environment.GetEnvironmentVariable("HYPERION_PUBLISHER_PROBE_FILE");
        var file=published??Path.Combine(Environment.GetEnvironmentVariable("DOTNET_ROOT")??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"dotnet"),"dotnet.exe");
        var data=WindowsInstallerTrust.PublisherCertificate(file);
        using var certificate=X509CertificateLoader.LoadCertificate(data);
        Assert.NotEmpty(certificate.Subject);
        if(published is not null)
        {
            WindowsPublisherEnrollment.ValidateCertificate(certificate,DateTimeOffset.UtcNow);
            Assert.Equal(WindowsPublisherEnrollment.PublisherSha256,Convert.ToHexString(SHA256.HashData(data)));
        }
    }
    [Fact]
    public void PinnedPublicCertificateAcceptsItsValidityWindowAndRefusesExpiredTrustEnrollment()
    {
        using var certificate=X509CertificateLoader.LoadCertificateFromFile(Path.Combine(AppContext.BaseDirectory,"TestData","hyperion-publisher.cer"));
        Assert.False(certificate.HasPrivateKey);
        WindowsPublisherEnrollment.ValidateCertificate(certificate,new DateTimeOffset(certificate.NotBefore.ToUniversalTime().AddHours(1)));
        Assert.Throws<InvalidDataException>(()=>WindowsPublisherEnrollment.ValidateCertificate(certificate,new DateTimeOffset(certificate.NotAfter.ToUniversalTime().AddHours(1))));
    }
}
