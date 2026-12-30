using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication.Cookies;
using Quibbon.Platform;

namespace Quibbon.Accounts;

/// <summary>
/// The sign-ins that are good now. A cookie only counts while its sign-in is in here, so signing out ends it wherever a copy of the cookie is.
/// The file holds only hashes, so nobody can sign in with what is in it.
/// </summary>
/// <param name="path">Null: they end with this process.</param>
public sealed class SignIns(string? path, TimeProvider clock)
{
    private const string Id = "sign-in";
    private const int MostOfOne = 50;

    /// <param name="Hash">Of the id in the cookie.</param>
    /// <param name="Name">Of the account, by its id, because two clients may both have an anna. The token has only a name.</param>
    private sealed record SignedIn(string Hash, string Name, DateTimeOffset Until);

    private readonly Lock _lock = new();
    private List<SignedIn> _all = path is null ? [] : [.. (OwnFile.Read<List<SignedIn>>(path) ?? []).Where(s => s is { Hash: not null, Name: not null })];

    /// <summary>Lets the cookies of these options count only together with a sign-in here.</summary>
    /// <param name="current">Who the cookie belongs to now, or null when it is not good any more.</param>
    public void Guard(CookieAuthenticationOptions options, Func<ClaimsPrincipal, ClaimsPrincipal?> current)
    {
        options.Events.OnSigningIn = context =>
        {
            // In the same browser, the new one takes the place of the old one.
            End(context.HttpContext.User);
            ((ClaimsIdentity)context.Principal!.Identity!).AddClaim(new Claim(Id, Begin(context.Principal.FindFirstValue(DashboardAuth.AccountId) ?? context.Principal.Identity.Name ?? "", options.ExpireTimeSpan)));
            return Task.CompletedTask;
        };
        options.Events.OnSigningOut = context =>
        {
            End(context.HttpContext.User);
            return Task.CompletedTask;
        };
        options.Events.OnValidatePrincipal = context =>
        {
            // From the account as it is now: a role that changed counts at once, and who was removed is out.
            if (context.Principal is not { } asked || asked.FindFirstValue(Id) is not { } id || !IsGood(id, options.SlidingExpiration ? options.ExpireTimeSpan : null) || current(asked) is not { } user)
            {
                context.RejectPrincipal();
                return Task.CompletedTask;
            }

            ((ClaimsIdentity)user.Identity!).AddClaim(new Claim(Id, id));
            context.ReplacePrincipal(user);
            return Task.CompletedTask;
        };
    }

    private string Begin(string name, TimeSpan lasts)
    {
        var id = RandomNumberGenerator.GetHexString(32, lowercase: true);
        lock (_lock)
        {
            var now = clock.GetUtcNow();
            _all.RemoveAll(s => s.Until <= now);
            if (_all.Count(s => s.Name == name) >= MostOfOne) _all.Remove(_all.First(s => s.Name == name));
            _all.Add(new SignedIn(HashOf(id), name, now + lasts));
            Save();
        }

        return id;
    }

    /// <param name="lasts">So long from now, when using it makes it last longer.</param>
    private bool IsGood(string id, TimeSpan? lasts)
    {
        var (hash, now) = (HashOf(id), clock.GetUtcNow());
        lock (_lock)
        {
            var at = _all.FindIndex(s => s.Hash == hash);
            if (at < 0 || _all[at].Until <= now) return false;
            // The cookie is renewed after half of its time. This is a little earlier, so that it never ends before the cookie.
            if (lasts is { } time && _all[at].Until - now < time * 0.6)
            {
                _all[at] = _all[at] with { Until = now + time };
                Save();
            }

            return true;
        }
    }

    private void End(ClaimsPrincipal user)
    {
        if (user.FindFirstValue(Id) is not { } id) return;
        lock (_lock)
            if (_all.RemoveAll(s => s.Hash == HashOf(id)) > 0) Save();
    }

    private static string HashOf(string id) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)));

    private void Save()
    {
        if (path is not null) OwnFile.Write(path, _all);
    }
}
