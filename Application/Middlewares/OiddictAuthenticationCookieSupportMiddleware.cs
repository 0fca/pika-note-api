using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace PikaNoteAPI.Application.Middlewares;

public class OiddictAuthenticationCookieSupportMiddleware
{
   private readonly RequestDelegate _next;

   public OiddictAuthenticationCookieSupportMiddleware(RequestDelegate next)
   {
      _next = next;
   }

   public async Task InvokeAsync(HttpContext context)
   {
      if (Startup.CountIdentityCookies(context.Request) > 0)
      {
         var token = context.Request.Cookies[".AspNet.Identity"];
         context.Request.Headers["Authorization"] =
            $"Bearer {token}";
      } 
      await _next(context);
   }
}