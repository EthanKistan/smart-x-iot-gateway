using Microsoft.JSInterop;
using SmartX.Core.Contracts;

namespace SmartX.Client.Services;

/// <summary>
/// Who is on shift in this browser. The name is remembered in localStorage so a returning
/// operator is recognised without signing in again, and every page shares one instance, so the
/// sidebar, the dashboard and the issue board all agree on the operator's points and streak.
/// </summary>
public sealed class OperatorSession(SmartXApiClient api, IJSRuntime js)
{
    private const string StorageKey = "smartx.operator";

    private Task? _initialising;

    public string? Name { get; private set; }

    /// <summary>The summary from the start of this shift; null until the gateway has answered.</summary>
    public VisitSummaryDto? Summary { get; private set; }

    /// <summary>The operator's record, kept current as they act on issues.</summary>
    public OperatorProfileDto? Profile { get; private set; }

    public string? Error { get; private set; }

    public bool IsSignedIn => Name is not null;

    /// <summary>Raised whenever the operator, their summary or their points change.</summary>
    public event Action? Changed;

    /// <summary>
    /// Reads the remembered operator and starts their shift. Safe to call from every component:
    /// the first caller does the work and the rest await the same task.
    /// </summary>
    public Task InitialiseAsync() => _initialising ??= LoadAsync();

    private async Task LoadAsync()
    {
        string? remembered = null;

        try
        {
            remembered = await js.InvokeAsync<string?>("localStorage.getItem", StorageKey);
        }
        catch (JSException)
        {
            // Storage blocked (private window, strict settings): the operator just signs in each time.
        }

        if (!string.IsNullOrWhiteSpace(remembered))
        {
            await SignInAsync(remembered);
        }
    }

    /// <summary>Starts or continues a shift for <paramref name="name"/>. Returns an error message, or null.</summary>
    public async Task<string?> SignInAsync(string name)
    {
        var trimmed = name.Trim();
        var result = await api.PostAsync<OperatorVisitRequest, VisitSummaryDto>(
            "api/operators/visit", new OperatorVisitRequest { Name = trimmed });

        if (!result.Succeeded)
        {
            Error = result.Error;
            Changed?.Invoke();
            return result.Error;
        }

        Name = result.Value!.Operator.Name;
        Summary = result.Value;
        Profile = result.Value.Operator;
        Error = null;

        try
        {
            await js.InvokeVoidAsync("localStorage.setItem", StorageKey, Name);
        }
        catch (JSException)
        {
            // Not remembered across visits, but the shift itself still works.
        }

        Changed?.Invoke();
        return null;
    }

    /// <summary>Re-reads the shift summary. Mid-shift this earns nothing and keeps the same "since".</summary>
    public Task<string?> RefreshAsync() => Name is null ? Task.FromResult<string?>(null) : SignInAsync(Name);

    public async Task SignOutAsync()
    {
        Name = null;
        Summary = null;
        Profile = null;

        try
        {
            await js.InvokeVoidAsync("localStorage.removeItem", StorageKey);
        }
        catch (JSException)
        {
            // Nothing was stored.
        }

        Changed?.Invoke();
    }

    /// <summary>Takes the updated record an issue action returned, so points show at once.</summary>
    public void Apply(OperatorProfileDto profile)
    {
        if (Name is null || !string.Equals(profile.Name, Name, StringComparison.OrdinalIgnoreCase)) return;
        Profile = profile;
        Changed?.Invoke();
    }
}
