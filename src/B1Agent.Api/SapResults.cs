using B1Agent.Core.Actions;
using B1Agent.Core.SapB1;

namespace B1Agent.Api;

/// <summary>Turns the expected failures of an endpoint that talks to SAP into problem responses.</summary>
internal static class SapResults
{
    public static async Task<IResult> From(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (ActionException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
        catch (ServiceLayerException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway);
        }
        catch (HttpRequestException)
        {
            return Results.Problem("SAP Business One is not reachable right now.", statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
