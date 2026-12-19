using Microsoft.JSInterop;

namespace TradingEngine.Client.Services;

internal static class BrowserInteropExtensions
{
    public static async ValueTask<bool> ConfirmAsync(this IJSRuntime js, string message)
    {
        try
        {
            return await js.InvokeAsync<bool>("confirm", message);
        }
        catch (Exception error) when (error is JSException or JSDisconnectedException)
        {
            return false;
        }
    }

    public static async ValueTask TryUpdateUiAsync(this IJSRuntime js, string identifier, params object?[] args)
    {
        try
        {
            await js.InvokeVoidAsync(identifier, args);
        }
        catch (Exception error) when (error is JSException or JSDisconnectedException)
        {
        }
    }
}
