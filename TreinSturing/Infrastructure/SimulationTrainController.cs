using System.Threading;
using System.Threading.Tasks;
using TreinSturing.Domain;

namespace TreinSturing.Infrastructure
{
    public sealed class SimulationTrainController : ITrainController
    {
        private readonly ILogSink _log;
        private bool _connected;

        public SimulationTrainController(ILogSink log)
        {
            _log = log;
        }

        public Task ConnectAsync(CancellationToken cancellationToken)
        {
            _connected = true;
            _log.Info("Simulation controller verbonden.");
            return Task.CompletedTask;
        }

        public Task SetSpeedAsync(int locoAddress, byte rawSpeed, CancellationToken cancellationToken)
        {
            if (!_connected)
            {
                throw new System.InvalidOperationException("Simulation controller is niet verbonden.");
            }

            _log.Info($"SIM TX -> loc={locoAddress}, rawSpeed={rawSpeed}, masked={(rawSpeed & 0x1F)}");
            return Task.CompletedTask;
        }

        public Task SetDirectionAsync(
    int locoAddress,
    byte direction,
    CancellationToken cancellationToken)
        {
            _log.Info($"SIM TX -> loc={locoAddress}, " +
                      $"richting={direction}");

            return Task.CompletedTask;
        }

        public Task SetFunctionAsync(
            int locoAddress,
            byte function,
            bool enabled,
            CancellationToken cancellationToken)
        {
            _log.Info($"SIM TX -> loc={locoAddress}, " +
                      $"F{function}={enabled}");

            return Task.CompletedTask;
        }

        public Task SetVolumeAsync(int locoAddress, byte volume, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (locoAddress == 5)
                _log.Info($"SIM TX -> loc={locoAddress}, volume={volume}, CV301[1]");
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken)
        {
            if (_connected)
            {
                _connected = false;
                _log.Info("Simulation controller ontkoppeld.");
            }

            return Task.CompletedTask;
        }
    }
}
