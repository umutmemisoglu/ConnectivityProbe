using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Xunit;

namespace ConnectivityProbe.Tests;

public class ReleaseInfoTests
{
    // ------------------------------------------------------------------ commit ve image etiketi

    [Theory]
    [InlineData("1.0.0+3F9C2a1b7d8e4056a9b1c2d3e4f5061728394a5b", "3f9c2a1b7d8e4056a9b1c2d3e4f5061728394a5b")]
    [InlineData("2.1.0-beta.3+abc1234", "abc1234")]
    [InlineData("1.0.0+build.5", null)]
    [InlineData("1.0.0", null)]
    [InlineData(null, null)]
    public void Commit_is_read_from_the_informational_version(string? informational, string? expected) =>
        Assert.Equal(expected, ReleaseInfo.CommitOf(informational));

    [Theory]
    [InlineData("registry.example.com/team/orders-api:1.4.2", "1.4.2")]
    [InlineData("registry.example.com:5000/orders-api:2025.11.24-3", "2025.11.24-3")]
    [InlineData("registry.example.com:5000/orders-api", null)]
    [InlineData("orders-api:1.4.2@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", "1.4.2")]
    [InlineData("orders-api@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", null)]
    public void Image_tag_is_taken_from_the_image_reference(string image, string? tag) => Assert.Equal(tag, ReleaseInfo.TagOf(image));

    [Fact]
    public void Digest_is_found_in_kubernetes_image_ids()
    {
        const string digest = "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        Assert.Equal(digest, ReleaseInfo.DigestOf("docker-pullable://registry.example.com/orders-api@" + digest));
        Assert.Equal(digest, ReleaseInfo.DigestOf(digest.ToUpperInvariant().Replace("SHA256", "sha256")));
        Assert.Null(ReleaseInfo.DigestOf("registry.example.com/orders-api:1.4.2"));
    }

    [Fact]
    public void Environment_variables_fill_in_what_the_assembly_does_not_say()
    {
        var env = new Dictionary<string, string>
        {
            ["GIT_COMMIT"] = "not a commit", ["COMMIT_SHA"] = "ABCDEF1234",
            ["IMAGE"] = "registry.example.com/orders-api:1.4.2", ["IMAGE_TAG"] = "ignored-when-image-has-a-tag",
        };
        var identity = new PodIdentity();
        ReleaseInfo.Apply(identity, "1.0.0", n => env.TryGetValue(n, out var v) ? v : null);
        Assert.Equal("abcdef1234", identity.Commit);
        Assert.Equal("registry.example.com/orders-api:1.4.2", identity.Image);
        Assert.Equal("1.4.2", identity.ImageTag);
        Assert.Equal("env", identity.ImageSource);

        // Assembly'deki commit önceliklidir; yalnızca etiket verilmişse image boş kalır.
        identity = new PodIdentity();
        ReleaseInfo.Apply(identity, "1.0.0+1234567", n => n == "APP_VERSION" ? "2025.11.24-3" : n == "GIT_SHA" ? "fedcba9" : null);
        Assert.Equal("1234567", identity.Commit);
        Assert.Null(identity.Image);
        Assert.Equal("2025.11.24-3", identity.ImageTag);

        // Biçimi uymayan değerler (boşluk, tırnak...) alınmaz.
        identity = new PodIdentity();
        ReleaseInfo.Apply(identity, null, n => n == "IMAGE_TAG" ? "1.0; rm -rf" : null);
        Assert.Null(identity.ImageTag);
        Assert.Null(identity.ImageSource);
    }

    // ------------------------------------------------------------------ hangi container'dayız

    private const string Uid = "6a1b2c3d-1111-2222-3333-444455556666";
    private const string OwnId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public void Own_container_is_found_in_mountinfo()
    {
        var env = new KubernetesEnvironment();
        KubernetesEnvironment.ReadOwnContainer(env,
            $"1234 1200 8:1 /var/lib/kubelet/pods/{Uid}/containers/orders-api/0f1e2d3c /dev/termination-log rw - ext4 /dev/sda1 rw\n" +
            $"1235 1200 8:1 /var/lib/containerd/io.containerd.grpc.v1.cri/containers/{OwnId}/hostname /etc/hostname rw\n" +
            "0::/\n");
        Assert.Equal("orders-api", env.ContainerName);
        Assert.Contains(OwnId, env.ContainerIds);
    }

    private static string PodJson(params (string Name, string Image, string Id)[] containers) =>
        "{\"spec\":{\"containers\":[" + string.Join(",", containers.Select(c => $"{{\"name\":\"{c.Name}\",\"image\":\"{c.Image}\",\"env\":[{{\"name\":\"DB_PASSWORD\",\"value\":\"x\"}}]}}")) + "]}," +
        "\"status\":{\"containerStatuses\":[" + string.Join(",", containers.Select(c =>
            $"{{\"name\":\"{c.Name}\",\"imageID\":\"docker-pullable://{c.Image.Split(':')[0]}@sha256:{new string('b', 64)}\",\"containerID\":\"containerd://{c.Id}\"}}")) + "]}}";

    [Fact]
    public void Image_of_our_own_container_is_chosen_even_with_sidecars()
    {
        var json = PodJson(("istio-proxy", "proxy:1.20", new string('c', 64)), ("orders-api", "registry.example.com/orders-api:1.4.2", OwnId));

        // Sidecar dışında tek container: kubelet yolu ya da container kimliği bilinmese de seçilir.
        var r = KubernetesImage.FromPod(json, new KubernetesEnvironment());
        Assert.Equal("ok", r.Status);
        Assert.Equal("orders-api", r.Container);
        Assert.Equal("registry.example.com/orders-api:1.4.2", r.Image);
        Assert.Equal("sha256:" + new string('b', 64), r.Digest);

        // İki uygulama container'ı: container kimliğinden bulunur, bilinmiyorsa "ambiguous".
        json = PodJson(("worker", "registry.example.com/worker:3", new string('d', 64)), ("orders-api", "registry.example.com/orders-api:1.4.2", OwnId));
        var env = new KubernetesEnvironment();
        env.ContainerIds.Add(OwnId);
        Assert.Equal("orders-api", KubernetesImage.FromPod(json, env).Container);
        Assert.Equal("worker", KubernetesImage.FromPod(json, new KubernetesEnvironment { ContainerName = "worker" }).Container);
        Assert.Equal("ambiguous", KubernetesImage.FromPod(json, new KubernetesEnvironment()).Status);
    }

    [Fact]
    public void Kubernetes_image_replaces_the_environment_variable()
    {
        var identity = new PodIdentity { Image = "old:1", ImageTag = "1", ImageSource = "env" };
        KubernetesImage.Apply(identity, new KubernetesImageResult { Status = "ok", Image = "registry.example.com/orders-api:1.4.2", Digest = "sha256:x" });
        Assert.Equal(("1.4.2", "kubernetes", "ok"), (identity.ImageTag, identity.ImageSource, identity.KubernetesApi));

        identity = new PodIdentity { ImageTag = "1", ImageSource = "env" };
        KubernetesImage.Apply(identity, new KubernetesImageResult { Status = "forbidden" });
        Assert.Equal(("1", "env", "forbidden"), (identity.ImageTag, identity.ImageSource, identity.KubernetesApi));
    }

    // ------------------------------------------------------------------ Kubernetes API isteği

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _code;
        private readonly string _body;
        public HttpRequestMessage? Request;
        public StubHandler(HttpStatusCode code, string body = "") { _code = code; _body = body; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = request;
            return Task.FromResult(new HttpResponseMessage(_code) { Content = new StringContent(_body) });
        }
    }

    private static KubernetesEnvironment TempEnvironment(string apiBase)
    {
        var token = Path.GetTempFileName();
        File.WriteAllText(token, "test-token\n");
        return new KubernetesEnvironment { ApiBase = new Uri(apiBase), TokenPath = token, Namespace = "shop", PodName = "orders-api-7d9f-x2k" };
    }

    [Fact]
    public async Task Only_our_own_pod_is_requested_with_the_service_account_token()
    {
        var env = TempEnvironment("https://10.0.0.1:443");
        var ok = new StubHandler(HttpStatusCode.OK, PodJson(("orders-api", "registry.example.com/orders-api:1.4.2", OwnId)));
        var r = await KubernetesImage.LookupAsync(env, TimeSpan.FromSeconds(5), CancellationToken.None, ok);
        Assert.Equal("ok", r.Status);
        Assert.Equal("https://10.0.0.1/api/v1/namespaces/shop/pods/orders-api-7d9f-x2k", ok.Request!.RequestUri!.ToString());
        Assert.Equal(HttpMethod.Get, ok.Request.Method);
        Assert.Equal("Bearer test-token", ok.Request.Headers.GetValues("Authorization").Single());

        Assert.Equal("forbidden", (await KubernetesImage.LookupAsync(env, TimeSpan.FromSeconds(5), CancellationToken.None, new StubHandler(HttpStatusCode.Forbidden))).Status);
        Assert.Equal("notFound", (await KubernetesImage.LookupAsync(env, TimeSpan.FromSeconds(5), CancellationToken.None, new StubHandler(HttpStatusCode.NotFound))).Status);
        var bad = await KubernetesImage.LookupAsync(env, TimeSpan.FromSeconds(5), CancellationToken.None, new StubHandler(HttpStatusCode.InternalServerError));
        Assert.Equal(("error", "HTTP 500"), (bad.Status, bad.Error));
    }

    // ------------------------------------------------------------------ TLS: cluster'ın kök sertifikası

    private static (X509Certificate2 Ca, X509Certificate2 Server) Certificates(string commonName = "kube-apiserver")
    {
        using var caKey = RSA.Create(2048);
        var caReq = new CertificateRequest("CN=test-cluster-ca", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        var ca = caReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

        using var key = RSA.Create(2048);
        var req = new CertificateRequest("CN=" + commonName, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("kubernetes.default.svc");
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        using var leaf = req.Create(ca, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(10), new byte[] { 1, 2, 3, 4 });
        // Windows'ta SslStream için anahtarın kalıcı bir sertifikada olması gerekir.
        var server = new X509Certificate2(leaf.CopyWithPrivateKey(key).Export(X509ContentType.Pkcs12));
        return (new X509Certificate2(ca.Export(X509ContentType.Cert)), server);
    }

    [Fact]
    public void Api_server_certificate_must_chain_to_the_cluster_ca_and_match_the_name()
    {
        var (ca, server) = Certificates();
        var (otherCa, _) = Certificates();
        Assert.True(KubernetesImage.IsTrusted(server, SslPolicyErrors.RemoteCertificateChainErrors, new[] { ca }));
        Assert.False(KubernetesImage.IsTrusted(server, SslPolicyErrors.RemoteCertificateChainErrors, new[] { otherCa }));
        Assert.False(KubernetesImage.IsTrusted(server, SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors, new[] { ca }));
        Assert.True(KubernetesImage.IsTrusted(server, SslPolicyErrors.None, new[] { otherCa }));   // sistem zaten güveniyor

        var pem = "-----BEGIN CERTIFICATE-----\n" + Convert.ToBase64String(otherCa.RawData, Base64FormattingOptions.InsertLineBreaks)
            + "\n-----END CERTIFICATE-----\n-----BEGIN CERTIFICATE-----\n" + Convert.ToBase64String(ca.RawData) + "\n-----END CERTIFICATE-----\n";
        Assert.Equal(2, KubernetesEnvironment.ReadCertificates(pem).Count);
    }

    // Gerçek HTTPS: cluster CA'sından imzalı sertifikayla cevap veren küçük bir "API sunucusu".
    private static async Task<(int Port, Task<string> Request)> FakeApiServer(X509Certificate2 certificate, string status, string body)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var served = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync();
                using var ssl = new SslStream(client.GetStream());
                await ssl.AuthenticateAsServerAsync(certificate);
                var buffer = new byte[16384];
                var n = await ssl.ReadAsync(buffer);
                var request = Encoding.ASCII.GetString(buffer, 0, n);
                var bytes = Encoding.UTF8.GetBytes(body);
                await ssl.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"));
                await ssl.WriteAsync(bytes);
                return request;
            }
            catch (Exception ex)
            {
                return "server error: " + ex.Message;
            }
            finally { listener.Stop(); }
        });
        await Task.Yield();
        return (port, served);
    }

    [Fact]
    public async Task Image_is_read_over_https_from_an_api_server_signed_by_the_cluster_ca()
    {
        var (ca, server) = Certificates();
        var (port, request) = await FakeApiServer(server, "200 OK", PodJson(("orders-api", "registry.example.com/orders-api:1.4.2", OwnId)));
        var env = TempEnvironment("https://127.0.0.1:" + port);
        env.Authorities.Add(ca);

        var r = await KubernetesImage.LookupAsync(env, TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.Equal("ok", r.Status);
        Assert.Equal("registry.example.com/orders-api:1.4.2", r.Image);
        var sent = await request;
        Assert.StartsWith("GET /api/v1/namespaces/shop/pods/orders-api-7d9f-x2k HTTP/1.1", sent);
        Assert.Contains("Authorization: Bearer test-token", sent);
    }

    [Fact]
    public async Task Token_is_not_sent_to_a_server_the_cluster_ca_did_not_sign()
    {
        var (_, server) = Certificates();
        var (otherCa, _) = Certificates();
        var (port, request) = await FakeApiServer(server, "200 OK", "{}");
        var env = TempEnvironment("https://127.0.0.1:" + port);
        env.Authorities.Add(otherCa);

        var r = await KubernetesImage.LookupAsync(env, TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.Equal("error", r.Status);
        Assert.DoesNotContain("test-token", await request);   // TLS el sıkışması başarısız: istek hiç gönderilmedi
    }
}
