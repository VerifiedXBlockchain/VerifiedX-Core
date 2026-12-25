using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A route of the signing server keeps parts of what it is sent. Every request model's text and list therefore
    /// declares how long it may be, and the body is held to that before the route reads it. These tests fail when a
    /// model gains a field with no bound, and when a route that takes a POST is added without saying which model its
    /// body is (or that it has none).
    /// </summary>
    [Trait("Category", "CodeRules")]
    public class FrostRequestModelBoundsTests
    {
        [Fact]
        public void Every_text_and_list_of_a_request_model_declares_its_bound()
        {
            var missing = new List<string>();
            var seen = new HashSet<Type>();
            void Check(Type model)
            {
                if (!seen.Add(model)) return;
                foreach (var property in model.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite && p.GetIndexParameters().Length == 0))
                {
                    var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
                    var bound = property.GetCustomAttribute<JsonBoundAttribute>();
                    var name = $"{model.Name}.{property.Name}";
                    if (type == typeof(string))
                    {
                        if (bound == null || bound.Bytes <= 0) missing.Add($"{name}: a text with no length");
                        continue;
                    }
                    if (type != typeof(string) && typeof(IEnumerable).IsAssignableFrom(type))
                    {
                        var element = type.IsGenericType ? type.GetGenericArguments().Last() : typeof(object);
                        if (bound?.Items == null) missing.Add($"{name}: a list with no size");
                        if (element == typeof(string)) { if (bound == null || bound.Bytes <= 0) missing.Add($"{name}: a list of texts with no length"); }
                        else if (element.IsClass) Check(element);
                        continue;
                    }
                    if (type.IsClass) Check(type);
                }
            }
            foreach (var model in FrostRequestBodyLimits.RequestModels.Values) Check(model);

            Assert.True(missing.Count == 0, "Declare a [JsonBound] for:\n  " + string.Join("\n  ", missing));
            Assert.Contains(typeof(VerifiedXCore.Bitcoin.Models.PinnedWithdrawalCoin), seen); // a model inside a model is held to it too
        }

        /// <summary>The signing server's routes that take a POST and read no body (the operator's).</summary>
        private static readonly string[] ReadNoBody =
        {
            "/frost/keystore/migrate", "/frost/keystore/bind", "/frost/pins/reconcile", "/frost/evidence/clear", "/frost/evidence/epoch",
            "/frost/evidence/release", "/frost/pins/clear", "/frost/withdrawals/rebuild", "/frost/dkg/reveal",
            "/frost/holder/address", // a holder's signed address, in the query
        };

        [Fact]
        public void Every_route_that_takes_a_POST_says_which_model_its_body_is()
        {
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var undeclared = new List<string>();
            var posts = 0;
            foreach (var endpoint in server.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
            {
                var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
                if (methods == null || !methods.Contains("POST")) continue;
                posts++;
                // The path without its route values: "/frost/dkg/round2/{sessionId}" is the route "/frost/dkg/round2".
                var path = Regex.Replace(endpoint.RoutePattern.RawText ?? "", @"(/\{[^}]*\})+$", "");
                if (FrostRequestBodyLimits.RequestModels.ContainsKey(path)) continue;
                if (FrostRequestBodyLimits.RoutesWithoutAModel.Contains(path) || ReadNoBody.Contains(path)) continue;
                undeclared.Add(path);
            }
            Assert.True(undeclared.Count == 0, "Add each to FrostRequestBodyLimits.RequestModels (with bounds on its model), or to RoutesWithoutAModel:\n  " + string.Join("\n  ", undeclared));
            Assert.True(posts >= FrostRequestBodyLimits.RequestModels.Count + FrostRequestBodyLimits.RoutesWithoutAModel.Count);
            // And a model named for a path is the one the path's body is held to.
            foreach (var (path, model) in FrostRequestBodyLimits.RequestModels)
                Assert.Equal(model, FrostRequestBodyLimits.ModelFor(path));
        }
    }
}
