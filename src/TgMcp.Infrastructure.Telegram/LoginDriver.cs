using Microsoft.Extensions.Logging;
using TgMcp.Application.Telegram;
using static TdLib.TdApi;
using static TdLib.TdApi.AuthorizationState;

namespace TgMcp.Infrastructure.Telegram;

/// <summary>What a step-by-step login needs next.</summary>
public enum LoginStepKind
{
    /// <summary>The phone number.</summary>
    Phone,

    /// <summary>The login code Telegram sent.</summary>
    Code,

    /// <summary>The two-step verification password.</summary>
    Password,

    /// <summary>Logged in.</summary>
    Ready,

    /// <summary>The login cannot continue.</summary>
    Failed,
}

/// <summary>A login step. <paramref name="Message"/> is shown to the owner (a rejection reason, a hint or who logged in).</summary>
/// <param name="Kind">What is needed next.</param>
/// <param name="Message">Optional text for the owner; never contains the owner's inputs.</param>
public sealed record LoginStep(LoginStepKind Kind, string? Message = null);

/// <summary>
/// A login driven by another UI than the terminal (the admin pages). Inputs are passed straight to TDLib and never logged or
/// stored by TgMcp. One driver owns the account's TDLib database while it is open; dispose it to release the database.
/// </summary>
public interface ILoginDriver : IAsyncDisposable
{
    /// <summary>Opens TDLib and returns the first step.</summary>
    Task<LoginStep> StartAsync(CancellationToken ct);

    /// <summary>Submits the answer to <paramref name="step"/> and returns the next step.</summary>
    Task<LoginStep> SubmitAsync(LoginStepKind step, string value, CancellationToken ct);
}

/// <summary>Creates login drivers for an account's options (a fake in tests).</summary>
public delegate ILoginDriver LoginDriverFactory(TelegramOptions options);

/// <summary>The TDLib login driver (the same steps as <see cref="LoginFlow"/>).</summary>
public sealed class TdLoginDriver : ILoginDriver
{
    private static readonly TimeSpan StepTimeout = TimeSpan.FromMinutes(2);

    private readonly TelegramOptions _o;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private TdSession? _session;
    private AuthorizationState? _state;

    /// <summary>Creates the driver; nothing is opened until <see cref="StartAsync"/>.</summary>
    public TdLoginDriver(TelegramOptions options, TimeProvider time, ILogger log)
    {
        _o = options;
        _time = time;
        _log = log;
    }

    /// <inheritdoc />
    public async Task<LoginStep> StartAsync(CancellationToken ct)
    {
        if (_o.Problem() is string problem) return new(LoginStepKind.Failed, problem);
        Directory.CreateDirectory(_o.DataDir);
        _session = new TdSession(_o, _time, _log);
        _state = await _session.WaitSettledAsync(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
        if (_session.ParametersError is string error) return new(LoginStepKind.Failed, TdTelegramClient.DatabaseProblem(error));
        return await MapAsync(_state, null, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<LoginStep> SubmitAsync(LoginStepKind step, string value, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(value);
        var session = _session ?? throw new InvalidOperationException("login not started");
        try
        {
            switch (step)
            {
                case LoginStepKind.Phone when _state is AuthorizationStateWaitPhoneNumber:
                    await session.CallAsync(new SetAuthenticationPhoneNumber { PhoneNumber = value.Trim() }, ct).ConfigureAwait(false);
                    break;
                case LoginStepKind.Code when _state is AuthorizationStateWaitCode:
                    await session.CallAsync(new CheckAuthenticationCode { Code = value.Trim() }, ct).ConfigureAwait(false);
                    break;
                case LoginStepKind.Password when _state is AuthorizationStateWaitPassword:
                    await session.CallAsync(new CheckAuthenticationPassword { Password = value }, ct).ConfigureAwait(false);
                    break;
                default:
                    return await MapAsync(_state, "that step is not expected now", ct).ConfigureAwait(false);
            }
        }
        catch (TelegramCallException e)
        {
            return await MapAsync(_state, "Telegram rejected this step: " + e.TdMessage, ct).ConfigureAwait(false);
        }
        _state = await session.WaitChangeAsync(_state, StepTimeout, ct).ConfigureAwait(false);
        return await MapAsync(_state, null, ct).ConfigureAwait(false);
    }

    private async Task<LoginStep> MapAsync(AuthorizationState? state, string? message, CancellationToken ct)
    {
        switch (state)
        {
            case AuthorizationStateReady:
                var me = await _session!.CallAsync(new GetMe(), ct).ConfigureAwait(false);
                return new(LoginStepKind.Ready, $"logged in as {me.FirstName} (user id {me.Id})");
            case AuthorizationStateWaitPhoneNumber:
                return new(LoginStepKind.Phone, message);
            case AuthorizationStateWaitCode:
                return new(LoginStepKind.Code, message);
            case AuthorizationStateWaitPassword p:
                return new(LoginStepKind.Password, message ?? (string.IsNullOrEmpty(p.PasswordHint) ? null : "hint: " + p.PasswordHint));
            case null:
                return new(LoginStepKind.Failed, "TDLib did not respond in time");
            default:
                return new(LoginStepKind.Failed, $"unsupported login step {state.GetType().Name}; log in to this account with an official app first");
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_session is not null) await _session.DisposeAsync().ConfigureAwait(false);
        _session = null;
    }
}
