using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using QuestionsHub.Blazor.Infrastructure.AgentApi;

namespace QuestionsHub.Blazor.Controllers.Api.Manage;

internal static class AgentApiResponses
{
    /// <summary>
    /// Runs an action and answers a refusal of the agent API: its status, <c>Retry-After</c> and <c>{ error }</c>, with
    /// <c>operationIndex</c> or <c>warnings</c> next to it when the refusal has them.
    /// </summary>
    public static async Task<IActionResult> Respond(this ControllerBase controller, Func<Task<IActionResult>> action)
    {
        try
        {
            return await action();
        }
        catch (AgentApiException ex)
        {
            if (ex.RetryAfterSeconds is { } seconds)
                controller.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);

            object body = ex switch
            {
                { OperationIndex: { } operationIndex } => new { error = ex.Message, operationIndex },
                { Warnings: { } warnings } => new { error = ex.Message, warnings },
                _ => new { error = ex.Message }
            };
            return controller.StatusCode(ex.StatusCode, body);
        }
    }
}
