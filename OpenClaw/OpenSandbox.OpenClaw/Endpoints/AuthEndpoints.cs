using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using OpenSandbox.OpenClaw.Contracts;
using OpenSandbox.OpenClaw.Data;
using OpenSandbox.OpenClaw.Domain;
using OpenSandbox.OpenClaw.Services;

namespace OpenSandbox.OpenClaw.Endpoints;

public static class AuthEndpoints
{
    public static RouteGroupBuilder MapAuthEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/meta", () => Results.Ok(new
        {
            application = "OpenClaw",
            version = EndpointHelpers.GetApplicationVersion()
        }));

        api.MapPost("/auth/login", async (LoginRequest request, OpenClawDbContext dbContext, PasswordService passwordService, HttpContext httpContext, CancellationToken cancellationToken) =>
        {
            var user = await dbContext.Users.FirstOrDefaultAsync(x => x.UserName == request.UserName, cancellationToken);
            if (user == null || user.Status != UserStatus.Active || !passwordService.VerifyPassword(user, request.Password))
            {
                return Results.Unauthorized();
            }

            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new(ClaimTypes.Name, user.UserName),
                new(ClaimTypes.GivenName, user.DisplayName),
                new(ClaimTypes.Role, user.Role.ToString())
            };
            var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
            await httpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
            return Results.Ok(new CurrentUserResponse(user.Id, user.UserName, user.DisplayName, user.Role.ToString()));
        });

        api.MapPost("/auth/logout", async (HttpContext httpContext) =>
        {
            await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Ok();
        }).RequireAuthorization();

        api.MapGet("/auth/me", async (ClaimsPrincipal principal, OpenClawDbContext dbContext, CancellationToken cancellationToken) =>
        {
            var user = await EndpointHelpers.GetCurrentUserAsync(principal, dbContext, cancellationToken);
            return user == null
                ? Results.Unauthorized()
                : Results.Ok(new CurrentUserResponse(user.Id, user.UserName, user.DisplayName, user.Role.ToString()));
        }).RequireAuthorization();

        return api;
    }
}
