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
    internal sealed class BlockReplyAttribute : Attribute, IAsyncResourceFilter, IAsyncActionFilter, IAsyncResultFilter
    {
        public bool WaitForCandidate { get; set; }

        internal static async Task<bool> Take(HttpContext context)
        {
            if (context.RequestAborted.IsCancellationRequested) return false;
            var source = RemoteIp.Text(context.Connection.RemoteIpAddress);
            var slot = await BlockServeLimits.Take(source ?? "", context.RequestAborted, context.Abort);
            if (slot == null) return false;
            context.Items[typeof(BlockReplyAttribute)] = slot;
            return !context.RequestAborted.IsCancellationRequested;
        }

        // The global RequestTurns action filter goes first. A request still in
        // its queue must not hold a place for a block it has not begun to read.
        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            if (WaitForCandidate || await Take(context.HttpContext)) await next();
            else context.Result = new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);
        }

        public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
        {
            try { await next(); }
            finally
            {
                // VerifyBlock can take its place inside the action. Result filters
                // need not run at all when an action fails or is cancelled.
                if (context.HttpContext.Items[typeof(BlockReplyAttribute)] is BlockServeLimits.Place place)
                    place.WorkEnded();
            }
        }

        public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
        {
            if (context.HttpContext.Items[typeof(BlockReplyAttribute)] is not BlockServeLimits.Place place
                || context.Result is not ObjectResult { Value: string text })
            {
                await next();
                return;
            }
            if (!place.Send(System.Text.Encoding.UTF8.GetByteCount(text)))
            {
                place.Dispose();
                context.Result = new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);
                await next();
                return;
            }
            try
            {
                context.HttpContext.Response.RegisterForDispose(place);
                var result = await next();
                if (result.Canceled || result.Exception != null) place.Dispose();
            }
            catch
            {
                place.Dispose();
                throw;
            }
        }
    }
}
