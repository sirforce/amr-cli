using System.Buffers.Text;
using System.Text.Json;

namespace Amr.Connection;

/// <summary>Who an Entra ID access token was issued to, read from its (unverified) claims for display.</summary>
public sealed record TokenIdentity(string? DisplayName, string? ObjectId, string? TenantId, bool IsApplication)
{
    public static TokenIdentity? FromAccessToken(string token)
    {
        var parts = token.Split('.');
        if (parts.Length < 2)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
            var root = doc.RootElement;
            string? Claim(string name) =>
                root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

            var upn = Claim("upn") ?? Claim("preferred_username") ?? Claim("unique_name") ?? Claim("email");
            var app = Claim("idtyp") == "app" || (upn is null && Claim("appid") is not null);
            var name = upn ?? (app ? $"app {Claim("app_displayname") ?? Claim("appid") ?? Claim("azp")}" : Claim("name"));
            return new TokenIdentity(name, Claim("oid"), Claim("tid"), app);
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }

    public override string ToString() => DisplayName ?? ObjectId ?? "(unknown)";
}
