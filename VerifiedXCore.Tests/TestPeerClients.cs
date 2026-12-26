using System;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Attestation.Net;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Some services make their client for short requests once, on first use, and with the handler a test has set at that
    /// moment (FrostPeerHttp.ShortHandlerForTests): every later test in the process would then send to that test's server.
    /// They are all made here, before any test sets one.
    /// </summary>
    internal static class TestPeerClients
    {
        internal static readonly Type[] MadeOnce = { typeof(BtcReportService), typeof(BtcValidatorSource), typeof(FrostKeyBackupService), typeof(FrostMPCService) };

        [ModuleInitializer]
        internal static void MakeThem()
        {
            foreach (var service in MadeOnce) RuntimeHelpers.RunClassConstructor(service.TypeHandle);
        }
    }

    [Collection("DbContextSequential")]
    public class TestPeerClientsTests
    {
        private sealed class OfOneTest : HttpClientHandler { }

        /// <summary>A service whose one client could be made with a test's handler is among those made before any test.</summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void AClientMadeOnce_HasNoTestsHandler()
        {
            var handler = typeof(HttpMessageInvoker).GetField("_handler", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var ofATest = new OfOneTest();
            var seen = 0;
            FrostPeerHttp.ShortHandlerForTests = ofATest;
            try
            {
                foreach (var type in typeof(FrostPeerHttp).Assembly.GetTypes())
                    foreach (var field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                        if (field.FieldType == typeof(HttpClient) && !type.ContainsGenericParameters && field.GetValue(null) is HttpClient client)
                        {
                            Assert.False(ReferenceEquals(ofATest, handler.GetValue(client)), $"{type.Name}.{field.Name} is made with a test's handler: add {type.Name} to TestPeerClients.MadeOnce");
                            seen++;
                        }
            }
            finally { FrostPeerHttp.ShortHandlerForTests = null; }
            Assert.True(seen >= TestPeerClients.MadeOnce.Length, $"{seen} clients seen");
        }
    }
}
