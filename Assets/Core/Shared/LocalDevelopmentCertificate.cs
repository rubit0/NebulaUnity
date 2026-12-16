#if UNITY_EDITOR
using System;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using UnityEngine.Networking;

namespace Nebula.Shared
{
    // An explicit, project-local pin for the Docker development server.
    internal sealed class LocalDevelopmentCertificate : CertificateHandler
    {
        private const string Path = "Library/Nebula/localhost-8443.cer";
        private readonly byte[] _expected;

        private LocalDevelopmentCertificate(byte[] expected) => _expected = expected;

        internal static void Apply(UnityWebRequest request)
        {
            if (request.uri.GetLeftPart(UriPartial.Authority) != "https://localhost:8443" ||
                request.redirectLimit != 0 || !File.Exists(Path))
            {
                return;
            }
            var bytes = File.ReadAllBytes(Path);
            using var certificate = new X509Certificate2(bytes);
            var now = DateTime.Now;
            if (now < certificate.NotBefore || now > certificate.NotAfter)
            {
                throw new InvalidOperationException("The local Nebula certificate is outside its validity period.");
            }
            request.certificateHandler = new LocalDevelopmentCertificate(bytes);
        }

        protected override bool ValidateCertificate(byte[] data) =>
            data != null && data.AsSpan().SequenceEqual(_expected);
    }
}
#endif
