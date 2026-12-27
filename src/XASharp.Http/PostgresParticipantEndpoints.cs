using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace XASharp.Http;

public static class PostgresParticipantEndpoints
{
    public static void MapPostgresParticipant<T>(this IEndpointRouteBuilder routes, string prefix, string identity,
        string connectionString, string token, Func<DbConnection, T, CancellationToken, Task> write) =>
        routes.MapPostgresParticipant(prefix, identity, connectionString, token, null, write);

    public static void MapPostgresParticipant<T>(this IEndpointRouteBuilder routes, string prefix, string identity,
        string connectionString, string token, PostgresHttpTables? tables, Func<DbConnection, T, CancellationToken, Task> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        var participant = new PostgresHttpParticipant(identity, connectionString, token, tables);
        var group = MapDecisions(routes, prefix, participant);
        group.MapPost("/prepare", async (Guid global, Guid branch, PrepareRequest<T> request, CancellationToken ct) =>
        {
            if (request.Work is null) return Results.BadRequest();
            var id = new BranchId(global, branch);
            var reply = await participant.PrepareAsync(id, request.Deadline, request.Isolation,
                SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request)), false, async db =>
                {
                    await write(db, request.Work, ct);
                    return BusinessReply.Empty;
                }, ct);
            return reply.Successful ? Results.Ok(new BranchReply(id, participant.Identity, "prepared")) : Results.StatusCode(reply.Status);
        });
    }

    public static void MapParticipantDecisions(this IEndpointRouteBuilder routes, string prefix, PostgresHttpParticipant participant)
    {
        var group = MapDecisions(routes, prefix, participant);
        group.MapPost("/vote", async (Guid global, Guid branch, [Microsoft.AspNetCore.Mvc.FromBody] int lastSequence, CancellationToken ct) =>
        {
            var id = new BranchId(global, branch);
            return await participant.VoteAsync(id, lastSequence, ct)
                ? Results.Ok(new WorkVote(id, participant.Identity, lastSequence, "prepared")) : Results.Conflict();
        });
    }

    private static RouteGroupBuilder MapDecisions(IEndpointRouteBuilder routes, string prefix, PostgresHttpParticipant participant)
    {
        var group = routes.MapGroup(prefix + "/{global:guid}/{branch:guid}");
        group.AddEndpointFilter(async (context, next) =>
        {
            var status = participant.Authenticate(context.HttpContext.Request.Headers);
            return status == 200 ? await next(context) : Results.StatusCode(status);
        });
        group.MapPost("/{action}", async (Guid global, Guid branch, string action, CancellationToken ct) =>
        {
            if (global == Guid.Empty || branch == Guid.Empty || action is not ("commit" or "rollback")) return Results.BadRequest();
            var id = new BranchId(global, branch);
            await participant.ResolveAsync(id, action == "commit" ? Decision.Commit : Decision.Rollback, ct);
            return Results.Ok(new BranchReply(id, participant.Identity, action));
        });
        return group;
    }
}
