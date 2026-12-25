using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Controllers;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Every host reads request bodies with System.Text.Json, which cannot build a Newtonsoft object: an action that took one
    /// was answered 400 before it ran, whatever was sent.
    /// </summary>
    public class ApiBodyBindingTests
    {
        [Fact]
        [Trait("Category", "CodeRules")]
        public void NoAction_TakesANewtonsoftObject()
        {
            var parameters = typeof(ValidatorController).Assembly.GetTypes()
                .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract)
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                    .SelectMany(m => m.GetParameters().Select(p => (Action: $"{t.Name}.{m.Name}", Parameter: p))))
                .ToList();
            Assert.Contains(parameters, p => p.Action == "ValidatorController.SignBurnAttestation");
            var newtonsoft = parameters
                .Where(p => typeof(JToken).IsAssignableFrom(Nullable.GetUnderlyingType(p.Parameter.ParameterType) ?? p.Parameter.ParameterType))
                .Select(p => $"{p.Action}({p.Parameter.Name})").ToList();
            Assert.True(newtonsoft.Count == 0, "Read the body as System.Text.Json.JsonElement or a typed model: " + string.Join(", ", newtonsoft));
        }
    }

    /// <summary>Requests to the validator API as a peer or the operator sends them: through its host, binder included.</summary>
    internal static class ValidatorApiHost
    {
        public static async Task<(HttpStatusCode Code, JObject Body)> PostAsync(string path, object body, bool asOperator = false)
        {
            using var server = new TestServer(new WebHostBuilder().UseStartup<StartupP2PCaster>());
            var ctx = await server.SendAsync(c =>
            {
                c.Request.Method = "POST";
                c.Request.Path = path;
                if (asOperator) c.Request.Headers[VerifiedXCore.Utilities.OperatorRoutes.TokenHeader] = VerifiedXCore.Utilities.OperatorRoutes.Token;
                c.Request.ContentType = "application/json";
                // With its length announced, as a client sends it: the host's body check reads it before the binder does.
                var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(body));
                c.Request.ContentLength = bytes.Length;
                c.Request.Body = new MemoryStream(bytes);
                c.Connection.RemoteIpAddress = IPAddress.Loopback;
            });
            using var reader = new StreamReader(ctx.Response.Body);
            var text = await reader.ReadToEndAsync();
            var json = text.Trim().StartsWith("\"") ? JsonConvert.DeserializeObject<string>(text)! : text;
            return ((HttpStatusCode)ctx.Response.StatusCode, JObject.Parse(json));
        }
    }
}
