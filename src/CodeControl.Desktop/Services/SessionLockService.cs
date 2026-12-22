using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using CodeControl.Application.Security;
using CodeControl.Desktop.ViewModels.Users;
using CodeControl.Desktop.Views;
using Microsoft.Extensions.DependencyInjection;

namespace CodeControl.Desktop.Services;

/// <summary>
/// Bloqueio da sessão por inatividade (seção 24): conta o tempo desde a última tecla ou movimento do mouse e,
/// passado o limite configurado, abre a janela de bloqueio sobre a principal. A aquisição não para.
/// </summary>
public sealed class SessionLockService(IServiceProvider services, SecurityPolicyService policy, IUserSession session)
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private DateTime _lastInput = DateTime.UtcNow;
    private TimeSpan _limit = TimeSpan.Zero;
    private Window? _owner;
    private bool _locked;
    private bool _started;

    /// <summary>Pedido de troca de usuário a partir da tela de bloqueio.</summary>
    public event EventHandler? SwitchUserRequested;

    public bool IsLocked => _locked;

    public async Task StartAsync(Window owner)
    {
        _owner = owner;
        _lastInput = DateTime.UtcNow;
        await ReloadPolicyAsync();
        if (_started)
        {
            return;
        }

        _started = true;
        InputManager.Current.PreProcessInput += (_, e) =>
        {
            if (e.StagingItem.Input is KeyboardEventArgs or MouseButtonEventArgs or MouseWheelEventArgs || (e.StagingItem.Input is MouseEventArgs && !_locked))
            {
                _lastInput = DateTime.UtcNow;
            }
        };
        policy.Changed += async (_, _) => await ReloadPolicyAsync();
        _timer.Tick += (_, _) => Check();
        _timer.Start();
    }

    /// <summary>Janela principal fechada (logout): não bloqueia mais até o próximo StartAsync.</summary>
    public void Detach() => _owner = null;

    private async Task ReloadPolicyAsync() => _limit = TimeSpan.FromMinutes(await policy.GetInactivityMinutesAsync());

    private void Check()
    {
        if (!_locked && _owner is { IsVisible: true } && session.IsAuthenticated && _limit > TimeSpan.Zero && DateTime.UtcNow - _lastInput >= _limit)
        {
            Lock($"Sessão bloqueada após {_limit.TotalMinutes:0} minuto(s) sem uso.");
        }
    }

    /// <summary>Bloqueia já (menu ou atalho Ctrl+L). Retorna verdadeiro se desbloqueado pela senha.</summary>
    public bool Lock(string reason = "Sessão bloqueada pelo usuário.")
    {
        if (_locked || _owner is null)
        {
            return false;
        }

        _locked = true;
        try
        {
            var vm = services.GetRequiredService<LockViewModel>();
            vm.Reason = reason;
            var window = new LockWindow(vm) { Owner = _owner };
            var unlocked = window.ShowDialog() == true;
            _lastInput = DateTime.UtcNow;
            if (!unlocked)
            {
                SwitchUserRequested?.Invoke(this, EventArgs.Empty);
            }

            return unlocked;
        }
        finally
        {
            _locked = false;
        }
    }
}
