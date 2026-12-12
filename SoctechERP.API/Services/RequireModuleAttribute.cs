using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace SoctechERP.API.Services
{
    // Runs as an authorization filter, i.e. before model binding and before the action body.
    // Grants access when the caller has any one of the listed modules enabled, or is SuperAdmin.
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
    public class RequireModuleAttribute : Attribute, IAsyncAuthorizationFilter
    {
        private readonly string[] _moduleCodes;

        public RequireModuleAttribute(params string[] moduleCodes)
        {
            _moduleCodes = moduleCodes;
        }

        public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
        {
            var user = context.HttpContext.User;
            if (user.Identity?.IsAuthenticated != true)
            {
                context.Result = new ChallengeResult();
                return;
            }

            var access = context.HttpContext.RequestServices.GetRequiredService<ModuleAccessService>();
            if (!await access.HasAnyModuleAsync(user, _moduleCodes))
            {
                context.Result = new ForbidResult();
            }
        }
    }
}
