using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using VerifiedXCore.P2P;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Controllers
{
    // The controller returns text before MVC has written it to the response. Keep
    // the same place as a hub reply until the response completes or disconnects.
    [AttributeUsage(AttributeTargets.Method)]
    internal sealed class BlockReplyAttribute : Attribute, IAsyncResourceFilter
    {
        internal static async Task<bool> Take(HttpContext context)
        {
            if (context.RequestAborted.IsCancellationRequested) return false;
            var source = RemoteIp.Text(context.Connection.RemoteIpAddress);
            var slot = await BlockServeLimits.TryEnterAsync(source ?? "", BlockServeLimits.WaitForPlace);
            if (slot == null) return false;
            context.Response.RegisterForDispose(slot);
            return !context.RequestAborted.IsCancellationRequested;
        }

        public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
        {
            if (await Take(context.HttpContext)) await next();
            else context.Result = new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);
        }
    }
}
