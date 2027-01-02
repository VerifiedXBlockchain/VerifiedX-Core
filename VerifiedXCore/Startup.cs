using ElmahCore;
using ElmahCore.Mvc;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Models;
using VerifiedXCore.Models.DST;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Utilities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;

namespace VerifiedXCore
{
    public class Startup
    {
        public static bool APIEnabled = false;
        public static bool IsTestNet = false;

        public Startup(IConfiguration configuration)
        {
            Configuration = configuration;
        }

        public IConfiguration Configuration { get; }

        // This method gets called by the runtime. Use this method to add services to the container.

        public void ConfigureServices(IServiceCollection services)
        {
            string path = GetPathUtility.GetDatabasePath();
            var logDirectory = path;
            var logFilePath = Path.Combine(logDirectory, "elmah.xml");

            // VX-03: the validator/consensus controller belongs to the validator host (StartupP2PCaster,
            // ValAPIPort) only. Default discovery also exposed all of its routes on this wallet API host.
            services.AddControllers(options => options.Filters.Add(new Trillium.ContractRequestReads.Filter())).ConfigureApplicationPartManager(apm =>
                apm.FeatureProviders.Add(new WithoutControllerFeatureProvider<Controllers.ValidatorController>()));
            //services.AddApiVersioning(options =>
            //{
            //    options.ReportApiVersions = true;
            //    options.DefaultApiVersion = new Microsoft.AspNetCore.Mvc.ApiVersion(1, 0);
            //});
            services.AddSwaggerGen(c => {
                c.CustomSchemaIds(type => type.ToString());
                c.CustomSchemaIds(type => $"{type.Name}_{System.Guid.NewGuid().ToString().Replace("-", "")}");
                c.SwaggerDoc("v1", new OpenApiInfo { Title = "VerifiedX CLI API", Version = "v1" });
                c.DocumentFilter<SwaggerDocumentFilter<Account>>();
                c.DocumentFilter<SwaggerDocumentFilter<AccountKeystore>>();
                c.DocumentFilter<SwaggerDocumentFilter<AccountStateTrei>>();
                c.DocumentFilter<SwaggerDocumentFilter<AdjNodeInfo>>();
                c.DocumentFilter<SwaggerDocumentFilter<AdjPool>>();
                c.DocumentFilter<SwaggerDocumentFilter<AdjudicatorPool>>();
                c.DocumentFilter<SwaggerDocumentFilter<Adjudicators>>();
                c.DocumentFilter<SwaggerDocumentFilter<AdjVoteInReqs>>();
                c.DocumentFilter<SwaggerDocumentFilter<Adnr>>();
                c.DocumentFilter<SwaggerDocumentFilter<Auction>>();
                c.DocumentFilter<SwaggerDocumentFilter<Beacons>>();
                c.DocumentFilter<SwaggerDocumentFilter<Bid>>();
                c.DocumentFilter<SwaggerDocumentFilter<BitcoinAccount>>();
                c.DocumentFilter<SwaggerDocumentFilter<BitcoinAdnr>>();
                c.DocumentFilter<SwaggerDocumentFilter<BitcoinTransaction>>();
                c.DocumentFilter<SwaggerDocumentFilter<BitcoinUTXO>>();
                c.DocumentFilter<SwaggerDocumentFilter<Block>>();
                c.DocumentFilter<SwaggerDocumentFilter<BTCTokenizePayload>>();
                c.DocumentFilter<SwaggerDocumentFilter<BTCTokenizeTransaction>>();
                c.DocumentFilter<SwaggerDocumentFilter<BTCTokenizeWithdrawalRaw>>();
                c.DocumentFilter<SwaggerDocumentFilter<BTCTokenizeTransactionMulti>>();
                c.DocumentFilter<SwaggerDocumentFilter<VBTCTransferInput>>();
                c.DocumentFilter<SwaggerDocumentFilter<DecShop>>();
                c.DocumentFilter<SwaggerDocumentFilter<DSTConnection>>();
                c.DocumentFilter<SwaggerDocumentFilter<FortisPool>>();
                c.DocumentFilter<SwaggerDocumentFilter<HDWallet>>();
                c.DocumentFilter<SwaggerDocumentFilter<Keystore>>();
                c.DocumentFilter<SwaggerDocumentFilter<Listing>>();
                c.DocumentFilter<SwaggerDocumentFilter<Message>>();
                c.DocumentFilter<SwaggerDocumentFilter<Mother>>();
                c.DocumentFilter<SwaggerDocumentFilter<Mother.Kids>>();
                c.DocumentFilter<SwaggerDocumentFilter<Mother.MotherJoinPayload>>();
                c.DocumentFilter<SwaggerDocumentFilter<Mother.MotherStartPayload>>();
                c.DocumentFilter<SwaggerDocumentFilter<NodeInfo>>();
                c.DocumentFilter<SwaggerDocumentFilter<Peers>>();
                c.DocumentFilter<SwaggerDocumentFilter<ReserveAccount>>();
                c.DocumentFilter<SwaggerDocumentFilter<ReserveAccount.ReserveAccountInfo>>();
                c.DocumentFilter<SwaggerDocumentFilter<ReserveAccount.ReserveAccountCreatePayload>>();
                c.DocumentFilter<SwaggerDocumentFilter<ReserveAccount.ReserveAccountRestorePayload>>();
                c.DocumentFilter<SwaggerDocumentFilter<ReserveAccount.SendNFTTransferPayload>>();
                c.DocumentFilter<SwaggerDocumentFilter<ReserveAccount.SendTransactionPayload>>();
                c.DocumentFilter<SwaggerDocumentFilter<SmartContractStateTrei>>();
                c.DocumentFilter<SwaggerDocumentFilter<Collection>>();
                c.DocumentFilter<SwaggerDocumentFilter<TaskAnswerResult>>();
                c.DocumentFilter<SwaggerDocumentFilter<TaskNumberAnswerV2>>();
                c.DocumentFilter<SwaggerDocumentFilter<TaskQuestion>>();
                c.DocumentFilter<SwaggerDocumentFilter<TaskWinner>>();
                c.DocumentFilter<SwaggerDocumentFilter<Token>>();
                c.DocumentFilter<SwaggerDocumentFilter<TokenAccount>>();
                c.DocumentFilter<SwaggerDocumentFilter<TokenDetails>>();
                c.DocumentFilter<SwaggerDocumentFilter<TokenFeature>>();
                c.DocumentFilter<SwaggerDocumentFilter<TokenizationFeature>>();
                c.DocumentFilter<SwaggerDocumentFilter<TopicTrei>>();
                c.DocumentFilter<SwaggerDocumentFilter<Transaction>>();
                c.DocumentFilter<SwaggerDocumentFilter<Validators>>();
                c.DocumentFilter<SwaggerDocumentFilter<Vote>>();
                c.DocumentFilter<SwaggerDocumentFilter<WorldTrei>>();
                var xmlFile = $"{Assembly.GetExecutingAssembly().GetName().Name}.xml";
                var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
                c.IncludeXmlComments(xmlPath);
                if(Globals.APIToken?.Length > 0 || Globals.AlwaysRequireAPIPassword)
                    c.OperationFilter<SwaggerHeaderFilter>();
            });

        }

        // This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
        public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
        {
            VerifiedXCore.Data.StoreRoom.UseStoreRoom(app);
            // An unhandled exception returns 500 with no body in every environment, as on the P2P hosts: the developer
            // exception page (Development) handed callers the stack trace, source paths and request values.
            app.UseExceptionHandler(errorApp => errorApp.Run(context =>
            {
                context.Response.StatusCode = 500;
                return Task.CompletedTask;
            }));
            app.UseQuietCutOffBodies();
            app.UseRequestGate(RequestGate.Side.Api);

            //app.UseElmah();

            // VX-03: refuse cross-origin browser requests and (unless openapi) non-loopback Host headers
            // before anything else runs. See ApiRequestGuard for why this cannot break a working client.
            app.Use((context, func) =>
            {
                var rejection = ApiRequestGuard.GetRejection(
                    context.Request.Host.Value,
                    context.Request.Headers["Origin"].FirstOrDefault(),
                    context.Request.Headers["Sec-Fetch-Site"].FirstOrDefault(),
                    Globals.OpenAPI);
                if (rejection != null)
                {
                    context.Response.StatusCode = 403;
                    return context.Response.WriteAsync(rejection);
                }
                return func.Invoke();
            });

            // Under openapi the API description is for token holders, like the API itself (Swagger does not run the MVC
            // filter): served only with the configured token, and not at all when the node has none (a per-request API
            // password cannot be checked here). A loopback-only node keeps it open to its operator's browser.
            app.Use((context, func) =>
            {
                if (Globals.OpenAPI && context.Request.Path.StartsWithSegments("/swagger")
                    && (Globals.APIToken == null || Globals.APIToken.Length == 0 || context.Request.Headers["apitoken"] != Globals.APIToken.ToUnsecureString()))
                {
                    context.Response.StatusCode = 403;
                    return Task.CompletedTask;
                }
                return func.Invoke();
            });

            // After the guard, so the API description gets the same Host and cross-origin protection as every route.
            app.UseSwagger();
            app.UseSwaggerUI(c => {
                c.SwaggerEndpoint("/swagger/v1/swagger.json", "VerifiedX API v1");
                c.DisplayRequestDuration();
            });

            //if(Globals.TestURL)
                //app.UseHttpsRedirection();

            app.UseRouting();

            // Before the gates below: whoever still sends a secret in the address is told where it goes now.
            app.UseMovedAddresses();

            // An action marked [OperatorRoute] answers the operator at the machine only, before its body is read.
            OperatorRoutes.UseOperatorRoutes(app);

            // Runs after UseRouting so the password-window exemption can check which action was selected.
            app.Use((context, func) =>
            {
                // VX-03: only the read-only explorer and the browser-wallet HTML shell skip the API gate.
                // /wallet/api/* (which signs and broadcasts) used to be exempt as a prefix.
                var reqPath = context.Request.Path.HasValue ? context.Request.Path.Value : "";
                if (ApiRequestGuard.IsGateExemptPath(context.Request.Method, reqPath))
                {
                    return func.Invoke();
                }

                if (APIEnabled)
                {
                    if (Globals.AlwaysRequireAPIPassword == true)
                    {
                        return func.Invoke();
                    }
                    if (Globals.APIUnlockTime == null)
                    {
                        return func.Invoke();
                    }
                    else
                    {
                        var now = DateTime.UtcNow;
                        if (ApiRequestGuard.IsUnlockWalletEndpoint(context.Request.Method, context.GetEndpoint()))
                        {
                            return func.Invoke();
                        }
                        if(now < Globals.APIUnlockTime)
                        {
                            return func.Invoke();
                        }
                        else
                        {
                            context.Response.StatusCode = 403;//if u want to return specific status code when not ready to accept requests
                            return Task.CompletedTask;
                        }
                    }
                }
                context.Response.StatusCode = 403;//if u want to return specific status code when not ready to accept requests
                return Task.CompletedTask;
            });

            app.UseAuthorization();

            app.UseEndpoints(endpoints =>
            {
                endpoints.MapControllers();
            });

            
        }
    }

    
}
