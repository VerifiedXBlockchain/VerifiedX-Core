using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace VerifiedXCore
{
    public class SwaggerHeaderFilter : IOperationFilter
    {
        public void Apply(OpenApiOperation operation, OperationFilterContext context)
        {
            if (operation.Parameters == null)
                operation.Parameters = new List<OpenApiParameter>();

            if (Globals.APIToken?.Length > 0)
                operation.Parameters.Add(new OpenApiParameter
                {
                    Name = "apitoken",
                    In = ParameterLocation.Header,
                    Description = "Authenticate API Token",
                    Required = false,
                });

            if (Globals.AlwaysRequireAPIPassword)
                operation.Parameters.Add(new OpenApiParameter
                {
                    Name = Controllers.ActionFilterController.ApiPasswordHeader,
                    In = ParameterLocation.Header,
                    Description = "API password",
                    Required = false,
                });

        }
    }
}
