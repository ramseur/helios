// SPDX-License-Identifier: BUSL-1.1
namespace Helios.Host.Auth;

public static class AccountApiResults
{
    /// <summary>Turns a failed <see cref="AccountResult"/> into the JSON API's response.</summary>
    public static IResult ForFailure(AccountResult result) => result.Failure switch
    {
        AccountFailure.Invalid => Results.ValidationProblem(result.Errors!.ToDictionary(e => e.Key, e => e.Value)),
        AccountFailure.Conflict => Results.Conflict(new { error = result.Message }),
        AccountFailure.WrongPassword or AccountFailure.IsSelf =>
            Results.Json(new { error = result.Message }, statusCode: StatusCodes.Status400BadRequest),
        AccountFailure.NotFound => Results.NotFound(),
        _ => throw new InvalidOperationException("A successful result has no failure response."),
    };
}
