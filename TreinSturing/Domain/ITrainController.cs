using System.Threading;
using System.Threading.Tasks;

namespace TreinSturing.Domain
{
    public interface ITrainController
    {
        Task ConnectAsync(CancellationToken cancellationToken);
        Task SetVolumeAsync(int locoAddress, byte volume, CancellationToken cancellationToken);
        Task SetSpeedAsync(int locoAddress, byte rawSpeed, CancellationToken cancellationToken);
        Task SetDirectionAsync(int locoAddress, byte direction, CancellationToken cancellationToken);
        Task SetFunctionAsync(int locoAddress, byte function, bool enabled, CancellationToken cancellationToken);
        Task DisconnectAsync(CancellationToken cancellationToken);
    }
}
