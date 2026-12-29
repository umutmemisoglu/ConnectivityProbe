using System;
using System.Text.RegularExpressions;

namespace ConnectivityProbe
{
    /// <summary>
    /// Hangi kodun ve hangi image'ın çalıştığı: uygulamanın derlendiği git commit'i ve container image'ı. Hiçbir ayar gerektirmez;
    /// bilgi bulunamazsa ilgili alan boş kalır.
    /// <list type="bullet">
    /// <item>Commit: .NET 8+ SDK derlerken commit'i AssemblyInformationalVersion'a "+&lt;commit&gt;" olarak yazar (kaynakta .git
    /// varsa; Docker build'inde .dockerignore .git/HEAD ve refs'i bırakıyorsa). Yoksa GIT_COMMIT gibi bir ortam değişkeni.</item>
    /// <item>Image: Kubernetes API'den pod'un kendi tanımı (bkz. <see cref="KubernetesImage"/>) ya da IMAGE / IMAGE_TAG gibi bir
    /// ortam değişkeni.</item>
    /// </list>
    /// Ortam değişkenlerinden yalnızca aşağıdaki adlar ve yalnızca biçimi uyan değerler okunur.
    /// </summary>
    internal static class ReleaseInfo
    {
        internal static readonly string[] CommitVariables = { "GIT_COMMIT", "GIT_SHA", "COMMIT_SHA", "SOURCE_COMMIT", "SOURCE_VERSION", "VCS_REF" };
        internal static readonly string[] ImageVariables = { "IMAGE", "IMAGE_NAME", "CONTAINER_IMAGE", "DOCKER_IMAGE" };
        internal static readonly string[] TagVariables =
        {
            "IMAGE_TAG", "IMAGE_VERSION", "APP_VERSION", "SERVICE_VERSION", "OTEL_SERVICE_VERSION", "DD_VERSION", "BUILD_NUMBER", "BUILD_VERSION"
        };

        private static readonly Regex CommitPattern = new Regex("^[0-9a-f]{7,40}$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        private static readonly Regex ImagePattern = new Regex(@"^[A-Za-z0-9][A-Za-z0-9._\-/:@]{0,299}$", RegexOptions.CultureInvariant);
        private static readonly Regex TagPattern = new Regex(@"^[A-Za-z0-9][A-Za-z0-9._\-+]{0,127}$", RegexOptions.CultureInvariant);
        private static readonly Regex DigestPattern = new Regex("sha256:[0-9a-f]{64}", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        /// <summary>Kimliğe commit'i ve (varsa) ortam değişkenlerindeki image bilgisini yazar.</summary>
        internal static void Apply(PodIdentity identity, string? informationalVersion, Func<string, string?> env)
        {
            identity.Commit = CommitOf(informationalVersion) ?? First(CommitVariables, env, v => NormalizeCommit(v));

            var image = First(ImageVariables, env, v => ImagePattern.IsMatch(v) ? v : null);
            var tag = First(TagVariables, env, v => TagPattern.IsMatch(v) ? v : null);
            if (image == null && tag == null) return;
            identity.Image = image;
            identity.ImageTag = (image != null ? TagOf(image) : null) ?? tag;
            identity.ImageDigest = image != null ? DigestOf(image) : null;
            identity.ImageSource = "env";
        }

        /// <summary>"1.4.0+3f9c2a1b..." → "3f9c2a1b..." (küçük harf). Ek bir commit değilse (ör. "+build.5") null.</summary>
        internal static string? CommitOf(string? informationalVersion)
        {
            if (string.IsNullOrEmpty(informationalVersion)) return null;
            var plus = informationalVersion!.IndexOf('+');
            return plus < 0 ? null : NormalizeCommit(informationalVersion.Substring(plus + 1));
        }

        private static string? NormalizeCommit(string value)
        {
            var v = value.Trim();
            return CommitPattern.IsMatch(v) ? v.ToLowerInvariant() : null;
        }

        /// <summary>
        /// Image referansının etiketi: "registry:5000/team/orders-api:1.4.2@sha256:..." → "1.4.2". Etiket yoksa null
        /// (registry portu etiket sayılmaz).
        /// </summary>
        internal static string? TagOf(string? image)
        {
            if (string.IsNullOrEmpty(image)) return null;
            var name = image!;
            var at = name.IndexOf('@');
            if (at >= 0) name = name.Substring(0, at);
            var slash = name.LastIndexOf('/');
            var colon = name.LastIndexOf(':');
            return colon > slash && colon < name.Length - 1 ? name.Substring(colon + 1) : null;
        }

        /// <summary>Metindeki image digest'i ("docker-pullable://repo@sha256:ab..." → "sha256:ab..."); yoksa null.</summary>
        internal static string? DigestOf(string? text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            var m = DigestPattern.Match(text);
            return m.Success ? m.Value.ToLowerInvariant() : null;
        }

        private static string? First(string[] names, Func<string, string?> env, Func<string, string?> accept)
        {
            foreach (var name in names)
            {
                var value = env(name)?.Trim();
                if (!string.IsNullOrEmpty(value) && accept(value!) is string ok) return ok;
            }
            return null;
        }
    }
}
