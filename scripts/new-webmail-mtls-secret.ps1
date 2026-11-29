[CmdletBinding()]
param()

$ErrorActionPreference = "Stop"
$key = [System.Security.Cryptography.RSA]::Create(3072)
try {
    $request = [System.Security.Cryptography.X509Certificates.CertificateRequest]::new(
        "CN=MailServer Webmail Deployment",
        $key,
        [System.Security.Cryptography.HashAlgorithmName]::SHA256,
        [System.Security.Cryptography.RSASignaturePadding]::Pkcs1
    )
    $request.CertificateExtensions.Add(
        [System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension]::new($true, $true, 0, $true))
    $request.CertificateExtensions.Add(
        [System.Security.Cryptography.X509Certificates.X509KeyUsageExtension]::new(
            [System.Security.Cryptography.X509Certificates.X509KeyUsageFlags]::KeyCertSign, $true))
    $now = [DateTimeOffset]::UtcNow
    $certificate = $request.CreateSelfSigned($now.AddMinutes(-5), $now.AddYears(3))
    try {
        $bundle = $certificate.Export([System.Security.Cryptography.X509Certificates.X509ContentType]::Pfx)
        try {
            [Convert]::ToBase64String($bundle)
        }
        finally {
            [Array]::Clear($bundle, 0, $bundle.Length)
        }
    }
    finally {
        $certificate.Dispose()
    }
}
finally {
    $key.Dispose()
}
