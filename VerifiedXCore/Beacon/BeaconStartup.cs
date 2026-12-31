using Microsoft.AspNetCore.Http.Features;
using VerifiedXCore.Services;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using System.Diagnostics;
using System.Net;

namespace VerifiedXCore.Beacon
{
    public class BeaconStartup
    {
        public BeaconStartup(IConfiguration configuration)
        {
            Configuration = configuration;
        }

        public IConfiguration Configuration { get; }
        public static string SaveArea =  GetPathUtility.GetBeaconPath();
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddMvc();
        }
        public void Configure(IApplicationBuilder app)
        {
            VerifiedXCore.Data.StoreRoom.UseStoreRoom(app);
            app.Use(Bitcoin.FROST.FrostConnectionLimits.TrackRequest); // an upload or download under way is not closed to make room
            app.UseRequestGate(RequestGate.Side.Peers);
            // Configure the request pipeline
            app.UseRouting();

            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/data", async context =>
                {
                    // Handle the GET request
                    var ipAddress = VerifiedXCore.Utilities.RemoteIp.Text(context.Connection.RemoteIpAddress);
                    await context.Response.WriteAsync($"Hello {ipAddress}, this is the server's response!");
                });

                endpoints.MapPost("/upload/{scUID}", async context =>
                {
                    // Increase the maximum request body size
                    try
                    {
                        var bodySize = context.Features.Get<IHttpMaxRequestBodySizeFeature>(); if (bodySize != null && !bodySize.IsReadOnly) bodySize.MaxRequestBodySize = BeaconFiles.LongestUpload; // (absent outside Kestrel, e.g. TestServer)
                        var scUID = context.Request.RouteValues["scUID"] as string;
                        var ipAddress = VerifiedXCore.Utilities.RemoteIp.Text(context.Connection.RemoteIpAddress);
                        // NEW-03 (follow-up): refuse before reading the body (up to 152 MB, spilled to disk) or creating
                        // folders unless this caller registered an upload for this contract.
                        if (scUID == null || BeaconData.AnnouncedFrom(ipAddress, scUID).Count == 0)
                        {
                            context.Response.StatusCode = StatusCodes.Status403Forbidden;
                            await context.Response.WriteAsync("No upload is registered for this contract from this address.");
                            return;
                        }
                        var (status, said) = await BeaconFiles.TakeAsync(context.Request, ipAddress, scUID);
                        context.Response.StatusCode = status;
                        if (said != null) await context.Response.WriteAsync(said);
                    }
                    catch(Exception ex)
                    {
                        Console.WriteLine($"Error: {ex.ToString()}");
                        if (!context.Response.HasStarted)
                            context.Response.StatusCode = StatusCodes.Status500InternalServerError; // or the sender reads it as taken
                    }
                    
                });

                endpoints.MapGet("/download/{scUID}/{fileName}", async context =>
                {
                    try
                    {
                        if (Globals.OptionalLogging)
                            Console.WriteLine("Optional Logging Enabled.");

                        var scUID = context.Request.RouteValues["scUID"] as string;
                        var fileName = context.Request.RouteValues["fileName"] as string;
                        var ipAddress = VerifiedXCore.Utilities.RemoteIp.Text(context.Connection.RemoteIpAddress);

                        if (Globals.OptionalLogging)
                        {
                            Console.WriteLine($"Starting download for NFT: {scUID}");
                            Console.WriteLine($"Filename: {fileName}");
                            Console.WriteLine($"IpAddress: {ipAddress}");
                        }

                        if (string.IsNullOrEmpty(fileName))
                        {
                            context.Response.StatusCode = StatusCodes.Status400BadRequest;
                            if (Globals.OptionalLogging)
                                Console.WriteLine("Filename was missing.");
                            await context.Response.WriteAsync("Filename was missing.");
                            return;
                        }

                        // NEW-03: resolve inside the contract's folder or refuse (a download read any file on Windows).
                        if (!BeaconPaths.TryResolve(SaveArea, scUID, fileName, out var filePath))
                        {
                            context.Response.StatusCode = StatusCodes.Status400BadRequest;
                            await context.Response.WriteAsync("Invalid file name.");
                            return;
                        }
                        bool fileExist = File.Exists(filePath);
                        if (!fileExist)
                        {
                            context.Response.StatusCode = StatusCodes.Status400BadRequest;
                            if (Globals.OptionalLogging)
                                Console.WriteLine("File was not found.");
                            await context.Response.WriteAsync("File was not found.");
                            return;
                        }

                        var beaconDataDb = BeaconData.GetBeacon();
                        if (beaconDataDb != null)
                        {
                            var bdd = beaconDataDb.FindOne(x => x.AssetName.ToLower() == fileName.ToLower() && x.DownloadIPAddress == ipAddress && x.SmartContractUID == scUID);
                            if (bdd != null)
                            {
                                context.Response.ContentType = "application/octet-stream";
                                context.Response.Headers.Add("Content-Disposition", $"attachment; filename=\"{fileName}\"");

                                await using var stream = new FileStream(filePath, FileMode.Open);
                                await stream.CopyToAsync(context.Response.Body);
                            }
                            else
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                if (Globals.OptionalLogging)
                                    Console.WriteLine("bdd was null!");
                                await context.Response.WriteAsync("bdd was null!");
                                return;
                            }
                        }
                        else
                        {
                            context.Response.StatusCode = StatusCodes.Status400BadRequest;
                            if (Globals.OptionalLogging)
                                Console.WriteLine("Beacon data was null. Insure beacon is synced.");
                            await context.Response.WriteAsync("Beacon data was null.");
                            return;
                        }
                    }
                    catch (Exception ex)
                    {
                        if (Globals.OptionalLogging)
                            Console.WriteLine($"Error: {ex}");
                        context.Response.StatusCode = StatusCodes.Status417ExpectationFailed;
                        return;
                    }
                    
                });
            });
        }

    }
}
