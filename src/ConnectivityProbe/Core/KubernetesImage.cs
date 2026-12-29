using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ConnectivityProbe
{
    /// <summary>Kubernetes API sorgusunun sonucu.</summary>
    internal sealed class KubernetesImageResult
    {
        /// <summary>
        /// ok: image okundu. forbidden: service account'un pod okuma yetkisi yok. unauthorized: token geçersiz. notFound: pod
        /// bulunamadı (ör. hostNetwork). ambiguous: pod'da birden fazla container var, hangisi olduğumuz anlaşılamadı. error: diğer.
        /// </summary>
        public string Status { get; set; } = "error";
        public string? Image { get; set; }
        public string? Digest { get; set; }
        public string? Container { get; set; }
        public string? Error { get; set; }
    }

    /// <summary>Pod'un Kubernetes API'ye erişmek için kullandığı bilgiler (service account klasörü ve ortam değişkenleri).</summary>
    internal sealed class KubernetesEnvironment
    {
        public Uri ApiBase { get; set; } = new Uri("https://kubernetes.default.svc");
        public string TokenPath { get; set; } = "";
        public List<X509Certificate2> Authorities { get; set; } = new List<X509Certificate2>();
        public string Namespace { get; set; } = "";
        public string PodName { get; set; } = "";
        /// <summary>Bu sürecin container'ının adı ve kimlikleri (/proc/self/mountinfo ve cgroup'tan; bulunamazsa boş).</summary>
        public string? ContainerName { get; set; }
        public HashSet<string> ContainerIds { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Kubernetes'te miyiz: API adresi, token, kök sertifika ve namespace varsa ortam bilgisi; yoksa null.</summary>
        public static KubernetesEnvironment? Detect(string serviceAccountDirectory)
        {
#if NETFRAMEWORK
            return null;   // .NET Framework: Windows/IIS; Kubernetes API'ye gidilmez
#else
            try
            {
                var host = Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST")?.Trim();
                var port = Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_PORT")?.Trim();
                var tokenPath = Path.Combine(serviceAccountDirectory, "token");
                var caPath = Path.Combine(serviceAccountDirectory, "ca.crt");
                var nsPath = Path.Combine(serviceAccountDirectory, "namespace");
                if (string.IsNullOrEmpty(host) || !File.Exists(tokenPath) || !File.Exists(caPath) || !File.Exists(nsPath)) return null;

                if (host!.IndexOf(':') >= 0 && !host.StartsWith("[", StringComparison.Ordinal)) host = "[" + host + "]";   // IPv6
                var pod = Environment.GetEnvironmentVariable("POD_NAME")?.Trim();
                if (string.IsNullOrEmpty(pod)) pod = Environment.GetEnvironmentVariable("HOSTNAME")?.Trim();
                if (string.IsNullOrEmpty(pod)) pod = Environment.MachineName;

                var env = new KubernetesEnvironment
                {
                    ApiBase = new Uri("https://" + host + ":" + (string.IsNullOrEmpty(port) ? "443" : port)),
                    TokenPath = tokenPath,
                    Authorities = ReadCertificates(File.ReadAllText(caPath)),
                    Namespace = File.ReadAllText(nsPath).Trim(),
                    PodName = pod!.ToLowerInvariant(),
                };
                if (env.Authorities.Count == 0 || env.Namespace.Length == 0) return null;
                ReadOwnContainer(env, ReadOrEmpty("/proc/self/mountinfo") + "\n" + ReadOrEmpty("/proc/self/cgroup"));
                return env;
            }
            catch (Exception)
            {
                return null;
            }
#endif
        }

        private static string ReadOrEmpty(string path)
        {
            try { return File.Exists(path) ? File.ReadAllText(path) : ""; }
            catch (Exception) { return ""; }
        }

        private static readonly Regex KubeletContainerPath = new Regex(@"/pods/[0-9a-f\-]{36}/containers/([a-z0-9]([a-z0-9\-]{0,61}[a-z0-9])?)/",
            RegexOptions.CultureInvariant);
        private static readonly Regex ContainerId = new Regex(@"(?<![0-9a-f])[0-9a-f]{64}(?![0-9a-f])", RegexOptions.CultureInvariant);

        /// <summary>
        /// Bu sürecin container'ı: kubelet her container'a /dev/termination-log'u
        /// /var/lib/kubelet/pods/&lt;pod-uid&gt;/containers/&lt;container-adı&gt;/... yolundan bağlar (mountinfo'da görünür);
        /// containerd / docker yolları ve cgroup'taki 64 karakterlik kimlikler de container kimliğiyle eşleştirilir.
        /// </summary>
        internal static void ReadOwnContainer(KubernetesEnvironment env, string procText)
        {
            var names = KubeletContainerPath.Matches(procText).Cast<Match>().Select(m => m.Groups[1].Value).Distinct().ToList();
            if (names.Count == 1) env.ContainerName = names[0];
            foreach (Match m in ContainerId.Matches(procText)) env.ContainerIds.Add(m.Value);
        }

        /// <summary>PEM dosyasındaki tüm sertifikalar (ca.crt birden fazla kök içerebilir).</summary>
        internal static List<X509Certificate2> ReadCertificates(string pem)
        {
            const string begin = "-----BEGIN CERTIFICATE-----", end = "-----END CERTIFICATE-----";
            var list = new List<X509Certificate2>();
            var at = 0;
            while ((at = pem.IndexOf(begin, at, StringComparison.Ordinal)) >= 0)
            {
                var stop = pem.IndexOf(end, at, StringComparison.Ordinal);
                if (stop < 0) break;
                var body = pem.Substring(at + begin.Length, stop - at - begin.Length);
                try { list.Add(new X509Certificate2(Convert.FromBase64String(Regex.Replace(body, @"\s+", "")))); }
                catch (Exception) { /* bozuk blok: atlanır */ }
                at = stop + end.Length;
            }
            return list;
        }
    }

    /// <summary>
    /// Pod'un çalıştırdığı container image'ını Kubernetes API'den okur: pod kendi tanımını
    /// (GET /api/v1/namespaces/&lt;ns&gt;/pods/&lt;pod&gt;) service account token'ıyla ister; kendi container'ının image'ını
    /// (ör. registry.example.com/orders-api:1.4.2) ve çalışan image'ın digest'ini alır.
    /// <para>
    /// Yalnızca kendi pod'u istenir, hiçbir şey değiştirilmez. Token yalnızca Kubernetes API'ye gönderilir; sunucu sertifikası
    /// cluster'ın kök sertifikasıyla (ca.crt) doğrulanır. Pod tanımından yalnızca container adı, image ve digest okunur; Monitor'e
    /// başka bir şey gitmez. Service account'un pod okuma yetkisi yoksa (çoğu cluster'da varsayılan) sonuç "forbidden" olur ve
    /// image ortam değişkenlerinden okunmaya çalışılır.
    /// </para>
    /// </summary>
    internal static class KubernetesImage
    {
        private static readonly string[] Sidecars = { "istio-proxy", "linkerd-proxy", "envoy", "envoy-sidecar", "vault-agent", "daprd", "cloudsql-proxy", "kuma-sidecar" };

        public static async Task<KubernetesImageResult> LookupAsync(KubernetesEnvironment env, TimeSpan timeout, CancellationToken ct,
            HttpMessageHandler? handler = null)
        {
            try
            {
                var token = File.ReadAllText(env.TokenPath).Trim();   // bound token'lar yenilenir: her sorguda yeniden okunur
                var url = new Uri(env.ApiBase, "/api/v1/namespaces/" + Uri.EscapeDataString(env.Namespace) + "/pods/" + Uri.EscapeDataString(env.PodName));
                using (var client = new HttpClient(handler ?? CreateHandler(env.Authorities), disposeHandler: true) { Timeout = timeout })
                using (var request = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
                    request.Headers.TryAddWithoutValidation("Accept", "application/json");
                    using (var response = await client.SendAsync(request, ct).ConfigureAwait(false))
                    {
                        switch (response.StatusCode)
                        {
                            case HttpStatusCode.Forbidden: return new KubernetesImageResult { Status = "forbidden" };
                            case HttpStatusCode.Unauthorized: return new KubernetesImageResult { Status = "unauthorized" };
                            case HttpStatusCode.NotFound: return new KubernetesImageResult { Status = "notFound" };
                        }
                        if (!response.IsSuccessStatusCode)
                            return new KubernetesImageResult { Error = "HTTP " + (int)response.StatusCode };
                        return FromPod(await response.Content.ReadAsStringAsync().ConfigureAwait(false), env);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                while (ex.InnerException != null) ex = ex.InnerException;
                return new KubernetesImageResult { Error = ex is OperationCanceledException ? "timeout" : ex.Message };
            }
        }

        /// <summary>Pod JSON'undan bu sürecin container'ını seçip image ve digest'i alır.</summary>
        internal static KubernetesImageResult FromPod(string json, KubernetesEnvironment env)
        {
            var pod = Json.Parse(json) as IDictionary<string, object?> ?? throw new FormatException("pod is not a JSON object");
            var containers = Json.GetObjectList(Json.GetObject(pod, "spec"), "containers")
                .Select(c => new { Name = Json.GetString(c, "name") ?? "", Image = Json.GetString(c, "image") }).Where(c => c.Name.Length > 0).ToList();
            var statuses = Json.GetObjectList(Json.GetObject(pod, "status"), "containerStatuses")
                .Select(c => new { Name = Json.GetString(c, "name") ?? "", ImageId = Json.GetString(c, "imageID"), Id = Json.GetString(c, "containerID") ?? "" })
                .ToList();

            // Hangi container olduğumuz: kubelet yolundaki ad → container kimliği → tek container → yan container'lar (sidecar) dışında tek.
            var name = containers.Any(c => c.Name == env.ContainerName) ? env.ContainerName : null;
            name ??= statuses.FirstOrDefault(s => env.ContainerIds.Any(id => s.Id.EndsWith(id, StringComparison.OrdinalIgnoreCase)))?.Name;
            if (name == null && containers.Count == 1) name = containers[0].Name;
            if (name == null)
            {
                var main = containers.Where(c => !Sidecars.Contains(c.Name, StringComparer.OrdinalIgnoreCase)).ToList();
                if (main.Count == 1) name = main[0].Name;
            }
            if (name == null) return new KubernetesImageResult { Status = "ambiguous" };

            var image = containers.First(c => c.Name == name).Image;
            var status = statuses.FirstOrDefault(s => s.Name == name);
            return new KubernetesImageResult
            {
                Status = "ok", Container = name, Image = string.IsNullOrWhiteSpace(image) ? null : image!.Trim(),
                Digest = ReleaseInfo.DigestOf(status?.ImageId) ?? ReleaseInfo.DigestOf(image)
            };
        }

        /// <summary>Kimliğe Kubernetes API sonucunu yazar: image okunduysa ortam değişkenlerindekinin yerine geçer.</summary>
        internal static void Apply(PodIdentity identity, KubernetesImageResult? result)
        {
            if (result == null) return;
            identity.KubernetesApi = result.Status;
            if (result.Status != "ok" || result.Image == null) return;
            identity.Image = result.Image;
            identity.ImageTag = ReleaseInfo.TagOf(result.Image);
            identity.ImageDigest = result.Digest;
            identity.ImageSource = "kubernetes";
        }

#if NETFRAMEWORK
        private static HttpMessageHandler CreateHandler(List<X509Certificate2> authorities) => new HttpClientHandler();
#else
        private static HttpMessageHandler CreateHandler(List<X509Certificate2> authorities) => new HttpClientHandler
        {
            UseProxy = false,   // cluster içi adres; HTTP(S)_PROXY ortam değişkenleri token'ı başka yere götürmesin
            ServerCertificateCustomValidationCallback = (_, cert, _, errors) => cert != null && IsTrusted(cert, errors, authorities)
        };
#endif

        /// <summary>
        /// API sunucusunun sertifikası güvenilir mi: ad uyumsuzluğu kabul edilmez; zincir hatası varsa zincir cluster'ın kök
        /// sertifikalarından (ca.crt) birine çıkmalıdır.
        /// </summary>
        internal static bool IsTrusted(X509Certificate2 certificate, SslPolicyErrors errors, IList<X509Certificate2> authorities)
        {
            if (errors == SslPolicyErrors.None) return true;
            if ((errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0) return false;
            using (var chain = new X509Chain())
            {
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
                foreach (var ca in authorities) chain.ChainPolicy.ExtraStore.Add(ca);
                if (!chain.Build(certificate)) return false;
                if (chain.ChainStatus.Any(s => s.Status != X509ChainStatusFlags.NoError && s.Status != X509ChainStatusFlags.UntrustedRoot)) return false;
                var root = chain.ChainElements[chain.ChainElements.Count - 1].Certificate;
                return authorities.Any(ca => ca.RawData.SequenceEqual(root.RawData));
            }
        }
    }
}
