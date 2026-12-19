using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Filters;

namespace VerifiedXCore.Trillium
{
    /// <summary>
    /// Every API request reads contract code within a budget per read (<see cref="ContractReadScope"/>, judged for the block
    /// after this node's tip): a wallet or API read of a body, a body that grows with the date say, ran with no limit and
    /// could hold the node for tens of seconds. Over a limit the read fails as an unreadable body does. Node-local: API
    /// requests decide nothing a block holds, and a transaction one submits is judged within its own scope as before.
    /// </summary>
    public sealed class ContractReadBudgetFilter : IAsyncActionFilter
    {
        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            using var scope = ContractReadScope.Begin((Globals.LastBlock?.Height ?? 0) + 1);
            await next();
        }
    }
}
