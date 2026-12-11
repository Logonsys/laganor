using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Laganor.Core.Identity;
using Laganor.Core.Storage;
using Laganor.Persistence.Audit;
using Laganor.Persistence.Identity;
using Laganor.Server.Identity;
using Laganor.Server.Targets;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace Laganor.Server.Api;

public sealed record StorageAuthorizationStartDto(string AuthorizationUrl);

public sealed record PendingStorageAuthorization(
    string DraftId,
    string UserId,
    string Kind,
    string RedirectUri,
    string CodeVerifier,
    string ReturnTo,
    byte[] BindingHash,
    DateTimeOffset ExpiresUtc);

public sealed class StorageAuthorizations
{
    public const string BindingCookie = "__Host-laganor-storage-auth";
    public const int MaxPending = 500;
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, PendingStorageAuthorization> _pending = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;

    public StorageAuthorizations(TimeProvider time)
    {
        _time = time;
    }

    public static CookieOptions BindingOptions() => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Lax,
        Path = "/",
        IsEssential = true,
        MaxAge = Lifetime,
    };

    public (string State, string Binding) Add(string draftId, string userId, string kind, string redirectUri, string codeVerifier, string returnTo)
    {
        var now = _time.GetUtcNow();
        foreach (var (key, value) in _pending)
        {
            if (value.ExpiresUtc <= now || (value.DraftId == draftId && value.UserId == userId))
            {
                _pending.TryRemove(key, out _);
            }
        }

        while (_pending.Count >= MaxPending)
        {
            var oldest = _pending.OrderBy(p => p.Value.ExpiresUtc).FirstOrDefault();
            if (oldest.Key is null || !_pending.TryRemove(oldest.Key, out _))
            {
                break;
            }
        }

        var state = SecureTokens.NewToken();
        var binding = SecureTokens.NewToken();
        _pending[Key(state)] = new PendingStorageAuthorization(draftId, userId, kind, redirectUri, codeVerifier, returnTo, SecureTokens.Hash(binding), now + Lifetime);
        return (state, binding);
    }

    public PendingStorageAuthorization? Take(string? state, string? binding)
    {
        if (string.IsNullOrEmpty(state) || string.IsNullOrEmpty(binding) || state.Length > 256 || binding.Length > 256)
        {
            return null;
        }

        if (!_pending.TryRemove(Key(state), out var pending))
        {
            return null;
        }

        return pending.ExpiresUtc > _time.GetUtcNow() && CryptographicOperations.FixedTimeEquals(pending.BindingHash, SecureTokens.Hash(binding))
            ? pending
            : null;
    }

    private static string Key(string state) => Convert.ToHexString(SecureTokens.Hash(state));
}

public static partial class StorageAuthorizationEndpoints
{
    public const string CallbackPrefix = "/api/v1/storage/";
    public const string CallbackSuffix = "/callback";
    public const string AuthorizedAction = "storage-target.authorized";

    public static void Map(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        api.MapPost("/storage-target-drafts/{id}/authorization", Start)
            .RequireAuthorization(Policies.Administer)
            .Returns<StorageAuthorizationStartDto>("StartStorageTargetDraftAuthorization");
        api.MapGet("/storage/{kind}/callback", CallbackAsync)
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitPolicies.Authentication)
            .WithName("CompleteStorageTargetAuthorization")
            .Produces(StatusCodes.Status302Found);
    }

    public static string RedirectUri(HttpRequest request, string kind)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Scheme + Uri.SchemeDelimiter + request.Host.Value + request.PathBase.Value + CallbackPrefix + kind + CallbackSuffix;
    }

    public static string ReturnPage(TargetDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        return draft.Original is { } original
            ? "/storage-targets/" + Uri.EscapeDataString(original.Id) + "/edit?draft=" + Uri.EscapeDataString(draft.Id)
            : "/add-target?draft=" + Uri.EscapeDataString(draft.Id);
    }

    private static Microsoft.AspNetCore.Http.HttpResults.Ok<StorageAuthorizationStartDto> Start(HttpContext context, string id, TargetDraftServices services, StorageAuthorizations authorizations)
    {
        var draft = services.Drafts.Find(id, context.User.RequireUserId()) ?? throw EndpointSupport.NotFound();
        var target = draft.Target.Clone();
        if (string.IsNullOrEmpty(target.Kind) || !services.Providers.TryResolve(target.Kind, out var provider) || provider is not IStorageAuthorizer authorizer)
        {
            throw new ApiException(StatusCodes.Status409Conflict, StorageAuthorizationCodes.NotSupported);
        }

        if (services.Providers.Validate(target).FirstOrDefault(d => d.IsError) is { } invalid)
        {
            throw ApiException.Validation(invalid.Field ?? "settings", invalid.Code);
        }

        if (!authorizer.NeedsAuthorization(target))
        {
            throw new ApiException(StatusCodes.Status409Conflict, StorageAuthorizationCodes.NotSupported);
        }

        var redirectUri = RedirectUri(context.Request, target.Kind);
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(48));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var (state, binding) = authorizations.Add(draft.Id, draft.OwnerId, target.Kind, redirectUri, verifier, ReturnPage(draft));
        Uri uri;
        try
        {
            uri = authorizer.BuildAuthorizationUri(target, services.Drafts.SourceFor(draft), new StorageAuthorizationRequest(redirectUri, state, challenge));
        }
        catch (StorageException ex)
        {
            authorizations.Take(state, binding);
            throw new ApiException(StatusCodes.Status400BadRequest, ex.Code);
        }

        context.Response.Cookies.Append(StorageAuthorizations.BindingCookie, binding, StorageAuthorizations.BindingOptions());
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(new StorageAuthorizationStartDto(uri.AbsoluteUri));
    }

    private static async Task<IResult> CallbackAsync(
        HttpContext context,
        string kind,
        string? code,
        string? state,
        string? error,
        TargetDraftServices services,
        StorageAuthorizations authorizations,
        IUserStore users,
        ILoggerFactory loggers)
    {
        context.Response.Headers.CacheControl = "no-store";
        var binding = context.Request.Cookies.TryGetValue(StorageAuthorizations.BindingCookie, out var value) ? value : null;
        context.Response.Cookies.Delete(StorageAuthorizations.BindingCookie, StorageAuthorizations.BindingOptions());
        var pending = authorizations.Take(state, binding);
        if (pending is null || !string.Equals(pending.Kind, kind, StringComparison.Ordinal))
        {
            return TypedResults.Redirect("/storage-targets?authorization-error=" + StorageAuthorizationCodes.StateInvalid);
        }

        var draft = services.Drafts.Find(pending.DraftId, pending.UserId);
        if (draft is null)
        {
            return TypedResults.Redirect("/storage-targets?authorization-error=" + StorageAuthorizationCodes.StateInvalid);
        }

        string Back(string? failure) => pending.ReturnTo + (failure is null ? "&authorization=connected" : "&authorization-error=" + Uri.EscapeDataString(failure));
        var user = await users.GetAsync(pending.UserId, context.RequestAborted).ConfigureAwait(false);
        if (user is null || !user.Enabled)
        {
            return TypedResults.Redirect("/storage-targets?authorization-error=" + StorageAuthorizationCodes.StateInvalid);
        }

        var actor = new AuditActor(user.Id, user.UserName);
        if (!string.IsNullOrEmpty(error) || string.IsNullOrEmpty(code))
        {
            draft.AuthorizationFailure = StorageAuthorizationCodes.Refused;
            await AuditAsync(context, services, actor, draft, AuditOutcome.Failure, StorageAuthorizationCodes.Refused).ConfigureAwait(false);
            return TypedResults.Redirect(Back(StorageAuthorizationCodes.Refused));
        }

        if (!services.Providers.TryResolve(kind, out var provider) || provider is not IStorageAuthorizer authorizer)
        {
            draft.AuthorizationFailure = StorageAuthorizationCodes.NotSupported;
            return TypedResults.Redirect(Back(StorageAuthorizationCodes.NotSupported));
        }

        await draft.Gate.WaitAsync(context.RequestAborted).ConfigureAwait(false);
        try
        {
            var grant = await authorizer.RedeemAsync(draft.Target.Clone(), services.Drafts.SourceFor(draft), code, pending.RedirectUri, pending.CodeVerifier, context.RequestAborted)
                .ConfigureAwait(false);
            services.Drafts.SetSecret(draft, grant.SecretName, grant.SecretValue);
            foreach (var (name, setting) in grant.Settings)
            {
                draft.Target.Settings[name] = setting;
            }

            draft.AuthorizationFailure = null;
            draft.Revision++;
        }
        catch (StorageException ex)
        {
            draft.AuthorizationFailure = ex.Code;
            Log.AuthorizationFailed(loggers.CreateLogger("Laganor.Server.Storage"), kind, ex.Code);
            await AuditAsync(context, services, actor, draft, AuditOutcome.Failure, ex.Code).ConfigureAwait(false);
            return TypedResults.Redirect(Back(ex.Code));
        }
        finally
        {
            draft.Gate.Release();
        }

        await AuditAsync(context, services, actor, draft, AuditOutcome.Success, null).ConfigureAwait(false);
        return TypedResults.Redirect(Back(null));
    }

    private static Task AuditAsync(HttpContext context, TargetDraftServices services, AuditActor actor, TargetDraft draft, AuditOutcome outcome, string? reason)
    {
        var detail = new JsonObject { ["draft"] = true, ["kind"] = draft.Target.Kind };
        if (reason is not null)
        {
            detail["reason"] = reason;
        }

        return services.Audit.WriteAsync(context, AuthorizedAction, outcome, actor, StorageTargetEndpoints.TargetType, draft.Original?.Id ?? draft.Target.Id, detail);
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Warning, Message = "Connecting a {Kind} storage account failed with {Code}")]
        public static partial void AuthorizationFailed(ILogger logger, string kind, string code);
    }
}
