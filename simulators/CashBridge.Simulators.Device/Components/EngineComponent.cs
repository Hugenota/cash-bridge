using CashBridge.Simulators.Device.Engine;
using Microsoft.AspNetCore.Components;

namespace CashBridge.Simulators.Device.Components;

/// <summary>A part of the page that draws itself again after every change of the device.</summary>
public abstract partial class EngineComponent : ComponentBase, IDisposable
{
    private ExecutionContext? _page;

    [Inject]
    private ILogger<EngineComponent> Logger { get; set; } = null!;

    [Inject]
    private protected AtmEngine Engine { get; set; } = null!;

    /// <summary>One picture for the whole drawing, because the engine can publish the next one at any moment.</summary>
    private protected AtmView View { get; private set; } = null!;

    public void Dispose()
    {
        Engine.Changed -= OnEngineChanged;
        GC.SuppressFinalize(this);
    }

    protected override void OnInitialized()
    {
        _page = ExecutionContext.Capture();
        Engine.Changed += OnEngineChanged;
        Update();
    }

    /// <summary>Called with every new <see cref="View"/>, before it is drawn.</summary>
    private protected virtual void OnViewChanged()
    {
    }

    private void Update()
    {
        View = Engine.Current;
        OnViewChanged();
    }

    // The engine calls from its own thread and does not wait for the screens. That thread does not know the language of the
    // customer, which belongs to the context of the page.
    private void OnEngineChanged() => ExecutionContext.Run(_page!, _ => _ = InvokeAsync(() =>
    {
        try
        {
            Update();
            StateHasChanged();
        }
#pragma warning disable CA1031 // The next change tries again, so one lost read must not end the page.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogFailed(Logger, exception);
        }
    }), null);

    [LoggerMessage(LogLevel.Error, "A part of the page could not follow the device")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
