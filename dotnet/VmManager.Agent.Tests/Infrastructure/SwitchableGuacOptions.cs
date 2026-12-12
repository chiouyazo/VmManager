using Microsoft.Extensions.Options;
using VmManager.Agent.Services.Rdp.WebTunnel;

namespace VmManager.Agent.Tests.Infrastructure;

public sealed class SwitchableGuacOptions : IOptionsMonitor<GuacOptions>
{
    private readonly GuacOptions _initial;
    private GuacOptions _current;

    public SwitchableGuacOptions(GuacOptions initial)
    {
        _initial = initial;
        _current = initial;
    }

    public GuacOptions CurrentValue => _current;

    public GuacOptions Get(string? name) => _current;

    public IDisposable? OnChange(Action<GuacOptions, string?> listener) => null;

    public IDisposable Use(Action<GuacOptions> change)
    {
        GuacOptions modified = new GuacOptions { Mode = GuacdMode.External };
        change(modified);
        _current = modified;
        return new Restore(this);
    }

    private sealed class Restore : IDisposable
    {
        private readonly SwitchableGuacOptions _owner;

        public Restore(SwitchableGuacOptions owner)
        {
            _owner = owner;
        }

        public void Dispose() => _owner._current = _owner._initial;
    }
}
