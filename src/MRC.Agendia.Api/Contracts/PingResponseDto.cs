namespace MRC.Agendia.Api.Contracts
{
    /// <summary>
    /// What Agendia resolved from the caller's token (#370). Every field comes from the token
    /// the caller themselves presented, so it discloses nothing they did not already hold.
    /// </summary>
    /// <param name="Service">Always "MRC.Agendia": confirms which service answered.</param>
    /// <param name="UtcNow">Server time, to spot a clock skew that would expire tokens early.</param>
    /// <param name="UserId">The "sub" Agendia read. Null means the claim did not arrive.</param>
    /// <param name="Roles">The roles Agendia resolved. Empty means they did not arrive.</param>
    /// <param name="Issuer">Which accepted issuer signed the token.</param>
    /// <param name="TokenUse">"service" for an M2M token; null for a user token.</param>
    public record PingResponseDto(
        string Service,
        DateTime UtcNow,
        string? UserId,
        IReadOnlyList<string> Roles,
        string? Issuer,
        string? TokenUse);
}
