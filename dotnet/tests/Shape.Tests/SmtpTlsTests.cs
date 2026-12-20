using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Shape.Core;
using Shape.Notify;
using Xunit;

namespace Shape.Tests;

/// <summary>Mirror of the PHP SMTP-over-TLS test: self-signed certificates are rejected unless verification is disabled.</summary>
public sealed class SmtpTlsTests
{
    private static X509Certificate2 SelfSigned()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return new X509Certificate2(cert.Export(X509ContentType.Pfx));
    }

    private static (bool Failed, bool HandshakeOk) Run(bool verify)
    {
        using var cert = SelfSigned();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var handshakeOk = false;
        var server = Task.Run(() =>
        {
            try
            {
                using var c = listener.AcceptTcpClient();
                using var ssl = new SslStream(c.GetStream());
                ssl.AuthenticateAsServer(cert);
                handshakeOk = true;
                var w = new StreamWriter(ssl) { NewLine = "\r\n", AutoFlush = true };
                var r = new StreamReader(ssl);
                w.WriteLine("220 fake");
                string? line;
                while ((line = r.ReadLine()) != null)
                {
                    if (line == ".") { w.WriteLine("250 queued"); continue; }
                    var cmd = line.Length >= 4 ? line[..4].ToUpperInvariant() : line;
                    w.WriteLine(cmd == "DATA" ? "354 go" : cmd == "QUIT" ? "221 bye" : "250 ok");
                    if (cmd == "QUIT") break;
                }
            }
            catch { /* client aborted the handshake */ }
        });
        var failed = false;
        try
        {
            new SmtpMailer(new NotificationTransport
            {
                Driver = "smtp", Host = "127.0.0.1", Port = port, Encryption = "ssl", From = "noreply@x.cz",
                TimeoutSeconds = 5, VerifyPeer = verify
            }).Send("a@x.cz", "Hi", "text");
        }
        catch { failed = true; }
        server.Wait(TimeSpan.FromSeconds(5));
        listener.Stop();
        return (failed, handshakeOk);
    }

    [Fact]
    public void Self_signed_certificate_is_rejected_by_default()
    {
        var (failed, _) = Run(verify: true);
        Assert.True(failed);
    }

    [Fact]
    public void Explicit_opt_out_accepts_self_signed_certificate()
    {
        var (failed, handshakeOk) = Run(verify: false);
        Assert.False(failed);
        Assert.True(handshakeOk);
    }
}
