using VerifiedXCore.Beacon;
using VerifiedXCore.Bitcoin.FROST;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography;

namespace VerifiedXCore.Arbiter
{
    public class ArbiterServer
    {
        /// <summary>The largest request the Arbiter takes: one Bitcoin transaction and the coins it spends.</summary>
        public const int MaxRequestBodyBytes = 1024 * 1024;

        /// <summary>
        /// The Arbiter's listener, where a connection is admitted by <paramref name="connectionLimits"/> before anything is read
        /// from it. A body over <see cref="MaxRequestBodyBytes"/> is refused before it is read.
        /// </summary>
        internal static void ConfigureKestrel(Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions options, int port, FrostConnectionLimits connectionLimits)
        {
            connectionLimits.Listen(options, port);
            options.Limits.MaxRequestBodySize = MaxRequestBodyBytes;
        }

        public static async Task Start()
        {
            try
            {
                if (Globals.IsArbiter)
                {
                    var builder = Host.CreateDefaultBuilder()
                    .ConfigureWebHostDefaults(webBuilder =>
                    {
                        webBuilder.UseKestrel(options => ConfigureKestrel(options, Globals.ArbiterPort, FrostConnectionLimits.Arbiter))
                        .UseStartup<ArbiterStartup>()
                        .ConfigureLogging(loggingBuilder => loggingBuilder.ClearProviders());
                    });

                    _ = builder.RunConsoleAsync();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex.ToString());
            }
        }

        #region Self Signed Cert
        private static X509Certificate2 GetSelfSignedCertificate()
        {
            var password = Guid.NewGuid().ToString();
            var commonName = "RBXSelfSignedCertAPI";
            var rsaKeySize = 2048;
            var years = 100;
            var hashAlgorithm = HashAlgorithmName.SHA256;

            using (var rsa = RSA.Create(rsaKeySize))
            {
                var request = new CertificateRequest($"cn={commonName}", rsa, hashAlgorithm, RSASignaturePadding.Pkcs1);

                request.CertificateExtensions.Add(
                  new X509KeyUsageExtension(X509KeyUsageFlags.DataEncipherment | X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.DigitalSignature, false)
                );
                request.CertificateExtensions.Add(
                  new X509EnhancedKeyUsageExtension(
                    new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false)
                );

                var certificate = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(years));
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    certificate.FriendlyName = commonName;

                // Return the PFX exported version that contains the key
                return new X509Certificate2(certificate.Export(X509ContentType.Pfx, password), password, X509KeyStorageFlags.MachineKeySet);
            }
        }

        #endregion
    }
}
