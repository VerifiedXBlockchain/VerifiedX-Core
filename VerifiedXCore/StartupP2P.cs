using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace VerifiedXCore
{
    public class StartupP2P
    {
        public static bool IsTestNet = false;
        public StartupP2P(IConfiguration configuration)
        {
            Configuration = configuration;
        }

        public IConfiguration Configuration { get; }

        // This method gets called by the runtime. Use this method to add services to the container.
        public void ConfigureServices(IServiceCollection services)
        {
            //services.AddControllers();
            services.AddSignalR(options => {
                options.AddFilter<RequestGate.HubCalls>();
                options.KeepAliveInterval = TimeSpan.FromSeconds(15); //check connections everyone 15 seconds
                options.ClientTimeoutInterval = TimeSpan.FromSeconds(60); //close connection after 60 seconds
                options.MaximumReceiveMessageSize = 1179648;
                options.StreamBufferCapacity = 25; //was 1024
                options.EnableDetailedErrors = false; // VX-23 (follow-up): no exception detail to remote peers
                options.MaximumParallelInvocationsPerClient = 200; // HAL-054 Fix: Limit concurrent invocations per client
            }).WithBoundedRequests().AddHubOptions<P2PBeaconServer>(options => {
                options.AddFilter<P2PBeaconServer.InTurn>();
                options.MaximumParallelInvocationsPerClient = 1; // the next is read once the last is answered: those that wait for a turn don't pile up
            });
            services.AddHostedService<ClientCallService>();
        }

        // This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
        public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
        {
            VerifiedXCore.Data.StoreRoom.UseStoreRoom(app);
            // VX-23 (adjacent): network-facing P2P host — an unhandled exception returns 500 with no body, never the
            // developer exception page (it was enabled whenever ASPNETCORE_ENVIRONMENT=Development).
            app.UseExceptionHandler(errorApp => errorApp.Run(context =>
            {
                context.Response.StatusCode = 500;
                return Task.CompletedTask;
            }));
            app.UseQuietCutOffBodies();
            app.UseRequestGateForHubs();

            //app.UseHttpsRedirection();

            app.UseRouting();
            app.UseWebSocketOnlyHubs();

            app.UseAuthorization();
            
            app.UseEndpoints(endpoints =>
            {
                //endpoints.MapControllers();

                //change to mother local DB rec
                if(Mother.GetMother() != null)
                {
                    endpoints.MapHub<P2PMotherServer>("/mother", options => {
                        HubTransports.WebSocketsOnly(options);
                        options.ApplicationMaxBufferSize = 1500000; // values might need tweaking if mem consumption gets too large
                        options.TransportMaxBufferSize = 1500000; // values might need tweaking if mem consumption gets too large
                    });
                }

                if(Globals.AdjudicateAccount == null)
                {
                    endpoints.MapHub<P2PServer>("/blockchain", options => {
                        HubTransports.WebSocketsOnly(options);
                        options.ApplicationMaxBufferSize = 1500000; // values might need tweaking if mem consumption gets too large
                        options.TransportMaxBufferSize = 1500000; // values might need tweaking if mem consumption gets too large                    
                    });
                    // Only where a beacon runs: no other node has an upload registered, so none has an answer for a beacon's
                    // clients. Read as the node starts, as StartupService.StartBeacon reads it for the beacon's file server.
                    if (Globals.SelfBeacon?.SelfBeaconActive == true)
                    {
                        endpoints.MapHub<P2PBeaconServer>("/beacon", options => {
                            HubTransports.WebSocketsOnly(options);
                            options.ApplicationMaxBufferSize = 1500000; // values might need tweaking if mem consumption gets too large
                            options.TransportMaxBufferSize = 1500000; // values might need tweaking if mem consumption gets too large
                        });
                    }
                }
                
                if(Globals.AdjudicateAccount != null)
                {
                    endpoints.MapHub<P2PAdjServer>("/adjudicator", options => {
                        HubTransports.WebSocketsOnly(options);
                        options.ApplicationMaxBufferSize = 8388608; // values might need tweaking if mem consumption gets too large
                        options.TransportMaxBufferSize = 8388608; // values might need tweaking if mem consumption gets too large
                    });
                    //endpoints.MapHub<ConsensusServer>("/consensus", options => {
                    //    options.ApplicationMaxBufferSize = 8388608; // values might need tweaking if mem consumption gets too large
                    //    options.TransportMaxBufferSize = 8388608; // values might need tweaking if mem consumption gets too large
                    //});
                }
                
                
            });
        }
    }
}
