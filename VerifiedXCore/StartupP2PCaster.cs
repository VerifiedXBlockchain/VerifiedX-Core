using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using VerifiedXCore.Controllers;
using VerifiedXCore.Nodes;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;


namespace VerifiedXCore
{
    public class StartupP2PCaster
    {
        public static bool IsTestNet = false;
        public StartupP2PCaster(IConfiguration configuration)
        {
            Configuration = configuration;
        }

        public IConfiguration Configuration { get; }

        // This method gets called by the runtime. Use this method to add services to the container.
        public void ConfigureServices(IServiceCollection services)
        {

            services.AddControllers(options => {
                options.EnableEndpointRouting = true;
                options.Filters.Add(new Utilities.RequestTurns());
                // No route here takes a form. For any route with a parameter, these would read one into memory, whatever the route does with
                // it, and in no count of the bodies held (BoundedJsonBodies counts those of routes that take one).
                options.ValueProviderFactories.RemoveType<FormValueProviderFactory>();
                options.ValueProviderFactories.RemoveType<FormFileValueProviderFactory>();
                options.ValueProviderFactories.RemoveType<JQueryFormValueProviderFactory>();
            }).ConfigureApplicationPartManager(apm =>
            {
                var controllerFeatureProvider = new ExcludeControllersFeatureProvider<ValidatorController>();
                apm.FeatureProviders.Add(controllerFeatureProvider);
            });


        }

        // This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
        public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
        {
            VerifiedXCore.Data.StoreRoom.UseStoreRoom(app);
            app.Use(Bitcoin.FROST.FrostConnectionLimits.TrackRequest); // a connection serving a request is not closed to make room
            // VX-23: the validator/consensus host is network-facing. An unhandled exception returns 500 with no body — never
            // the developer exception page (it was enabled whenever ASPNETCORE_ENVIRONMENT=Development).
            app.UseExceptionHandler(errorApp => errorApp.Run(context =>
            {
                context.Response.StatusCode = 500;
                return Task.CompletedTask;
            }));
            app.UseQuietCutOffBodies();
            app.UseRequestGate(RequestGate.Side.Peers);

            //app.UseHttpsRedirection();

            app.UseRouting();

            // An action marked [OperatorRoute] answers the operator at the machine only, before its body is read.
            Utilities.OperatorRoutes.UseOperatorRoutes(app);

            // A body is held to its action's model before the model binder builds anything from it.
            app.Use(Utilities.BoundedJsonBodies.ForActions(Utilities.BoundedJson.ValidatorApi, Utilities.BoundedJson.ValidatorApiBodies));

            app.UseAuthorization();

            app.UseEndpoints(endpoints =>
            {
                if (Globals.ValidatorAddress != null)
                {
                    // Map the Web API endpoint
                    endpoints.MapControllerRoute(
                        name: "validator_api",
                        pattern: "valapi/{controller=Validator}/{action=Index}/{id?}"
                    ).WithDisplayName("ValidatorAPI");
                }
            });
        }
    }
}
