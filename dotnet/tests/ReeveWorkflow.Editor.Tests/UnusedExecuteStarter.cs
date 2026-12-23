#pragma warning disable RWMACHINE001

using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.AspNetCore;

namespace ReeveWorkflow.Editor.Tests;

internal sealed class UnusedExecuteStarter : IWorkflowExecuteStarter
{
    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(WorkflowExecuteStart start, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public static WebApplication BuildApp()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton<IWorkflowExecuteStarter, UnusedExecuteStarter>();
        return builder.Build();
    }
}
