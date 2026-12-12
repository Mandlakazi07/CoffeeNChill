using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CoffeeNChillGateway.Controllers
{
    [Route("api/[controller]")]

    [ApiController]
    public class MenuController : ControllerBase
    {
        private readonly HttpClient _httpClient;

        public MenuController(IHttpClientFactory httpClientFactory)
        {
            _httpClient = httpClientFactory.CreateClient("Functions");
        }

        // Anyone can view the whole menu.
        [HttpGet]
        [AllowAnonymous]
        public async Task<IActionResult> GetMenu()
        {
            HttpResponseMessage response = await _httpClient.GetAsync(
                "menu",
                HttpContext.RequestAborted);

            return await ForwardResponseAsync(response, HttpContext.RequestAborted);
        }

        // Anyone can view the menu for one category.
        [HttpGet("category/{category}")]
        [AllowAnonymous]
        public async Task<IActionResult> GetMenuByCategory(string category)
        {
            string route = $"menu/category/{Uri.EscapeDataString(category)}";

            HttpResponseMessage response = await _httpClient.GetAsync(
                route,
                HttpContext.RequestAborted);

            return await ForwardResponseAsync(response, HttpContext.RequestAborted);
        }

        // Only Admin and Staff can add menu items.
        [HttpPost]
        [Authorize(Roles = "Admin,Staff")]
        public async Task<IActionResult> AddMenuItem([FromBody] JsonElement menuItemRequest)
        {
            var content = new StringContent(
                menuItemRequest.GetRawText(),
                Encoding.UTF8,
                "application/json");

            HttpResponseMessage response = await _httpClient.PostAsync(
                "menu",
                content,
                HttpContext.RequestAborted);

            return await ForwardResponseAsync(response, HttpContext.RequestAborted);
        }

        // Only Admin and Staff can update menu items.
        // The Functions route is menu/{category}/{id}, so both values are needed.
        [HttpPut("{category}/{id}")]
        [Authorize(Roles = "Admin,Staff")]
        public async Task<IActionResult> UpdateMenuItem(
            string category,
            string id,
            [FromBody] JsonElement menuItemRequest)
        {
            string route =
                $"menu/{Uri.EscapeDataString(category)}/{Uri.EscapeDataString(id)}";

            var content = new StringContent(
                menuItemRequest.GetRawText(),
                Encoding.UTF8,
                "application/json");

            HttpResponseMessage response = await _httpClient.PutAsync(
                route,
                content,
                HttpContext.RequestAborted);

            return await ForwardResponseAsync(response, HttpContext.RequestAborted);
        }

        // Only Admin and Staff can delete menu items.
        [HttpDelete("{category}/{id}")]
        [Authorize(Roles = "Admin,Staff")]
        public async Task<IActionResult> DeleteMenuItem(string category, string id)
        {
            string route =
                $"menu/{Uri.EscapeDataString(category)}/{Uri.EscapeDataString(id)}";

            HttpResponseMessage response = await _httpClient.DeleteAsync(
                route,
                HttpContext.RequestAborted);

            return await ForwardResponseAsync(response, HttpContext.RequestAborted);
        }

        // Forward the Azure Functions response to the client.
        private static async Task<IActionResult> ForwardResponseAsync(
            HttpResponseMessage response,
            CancellationToken cancellationToken)
        {
            string responseBody =
                await response.Content.ReadAsStringAsync(cancellationToken);

            return new ContentResult
            {
                Content = responseBody,
                ContentType =
                    response.Content.Headers.ContentType?.ToString()
                    ?? "application/json",
                StatusCode = (int)response.StatusCode
            };
        }
    }
}