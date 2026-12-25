using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TreinSturing.Configuration;
using TreinSturing.Infrastructure;
using TreinSturing.Domain;

namespace TreinSturing.Application
{
    public sealed class TrainSyncService
    {
        private readonly IPlcReader _plcReader;
        private readonly ITrainController _trainController;
        private readonly AppSettings _settings;
        private readonly ILogSink _log;
        private readonly Dictionary<int, byte> _lastSpeedByDb = new Dictionary<int, byte>();
        private readonly Dictionary<int, byte> _lastDirectionByDb = new Dictionary<int, byte>();
        private readonly Dictionary<int, uint> _lastFunctionsByDb = new Dictionary<int, uint>();

        private byte? _lastVolume;
        private Task _volumeTask = Task.CompletedTask;

        public TrainSyncService(IPlcReader plcReader, ITrainController trainController, AppSettings settings, ILogSink log)
        {
            _plcReader = plcReader;
            _trainController = trainController;
            _settings = settings;
            _log = log;
        }

        public IReadOnlyDictionary<int, byte> LastSpeedByDb => _lastSpeedByDb;

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            var rc = _plcReader.Connect(_settings.PlcIp, _settings.PlcRack, _settings.PlcSlot);
            if (rc != 0)
            {
                throw new InvalidOperationException("PLC connect error: code " + rc);
            }

            _log.Info($"PLC verbonden ({_settings.PlcIp}). Locomotief-DB's zoeken...");

            var discovery = new PlcDiscoveryService(_plcReader, _settings);
            var locomotiveDbs = discovery.DiscoverLocomotiveDbs();
            if (locomotiveDbs.Count == 0)
            {
                throw new InvalidOperationException("Geen locomotief-DB's gevonden in het scanbereik.");
            }

            _log.Info("Gevonden DB's: " + string.Join(", ", locomotiveDbs));
            _lastVolume = null;
            _lastSpeedByDb.Clear();
            _lastDirectionByDb.Clear();
            _lastFunctionsByDb.Clear();

            await _trainController.ConnectAsync(cancellationToken).ConfigureAwait(false);

            while (!cancellationToken.IsCancellationRequested)
            {
                foreach (var dbNumber in locomotiveDbs)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await PollDbAsync(dbNumber, cancellationToken).ConfigureAwait(false);
                }

                await Task.Delay(_settings.PollIntervalMs, cancellationToken).ConfigureAwait(false);
            }
        }

        public async Task PollDbAsync(
    int dbNumber,
    CancellationToken cancellationToken)
        {
            if (!PlcDiscoveryService.IsLocomotiveDb(dbNumber)) return;
            var data = _plcReader.ReadDbBytes(
                dbNumber,
                _settings.PlcStart,
                _settings.PlcLength);

            if (data == null || data.Length < 7)
                return;

            // PLC uitlezen
            byte currentSpeed = data[1];
            byte currentDirection = data[2];

            // Alle 32 functies samenvoegen
            uint currentFunctions =
                (uint)data[3] |
                ((uint)data[4] << 8) |
                ((uint)data[5] << 16) |
                ((uint)data[6] << 24);

            // ========================================
            // SNELHEID
            // ========================================

            byte lastSpeed;

            if (!_lastSpeedByDb.TryGetValue(
                    dbNumber, out lastSpeed)
                || lastSpeed != currentSpeed)
            {
                _log.Info($"DB{dbNumber}: snelheid = {currentSpeed}");

                await _trainController.SetSpeedAsync(
                    dbNumber,
                    currentSpeed,
                    cancellationToken).ConfigureAwait(false);

                _lastSpeedByDb[dbNumber] = currentSpeed;
            }

            // ========================================
            // RIJRICHTING
            // ========================================

            byte lastDirection;

            if (!_lastDirectionByDb.TryGetValue(
                    dbNumber, out lastDirection)
                || lastDirection != currentDirection)
            {
                // Alleen richting wijzigen bij snelheidsopdracht 0
                if ((currentSpeed & 0x1F) == 0)
                {
                    if (currentDirection == 1 ||
                        currentDirection == 2)
                    {
                        _log.Info($"DB{dbNumber}: richting = " +
                                  $"{currentDirection}");

                        await _trainController.SetDirectionAsync(
                            dbNumber,
                            currentDirection,
                            cancellationToken).ConfigureAwait(false);
                    }

                    _lastDirectionByDb[dbNumber] = currentDirection;
                }
            }

            // ========================================
            // FUNCTIES F0 T/M F31
            // ========================================

            uint lastFunctions;

            if (_lastFunctionsByDb.TryGetValue(
                    dbNumber, out lastFunctions))
            {
                // XOR bepaalt welke bits veranderd zijn
                uint changedFunctions =
                    lastFunctions ^ currentFunctions;

                for (byte f = 0; f < 32; f++)
                {
                    uint mask = 1u << f;

                    if ((changedFunctions & mask) == 0)
                        continue;

                    bool enabled =
                        (currentFunctions & mask) != 0;

                    _log.Info($"DB{dbNumber}: F{f} = {enabled}");

                    await _trainController.SetFunctionAsync(
                        dbNumber,
                        f,
                        enabled,
                        cancellationToken).ConfigureAwait(false);
                }
            }

            _lastFunctionsByDb[dbNumber] = currentFunctions;

            // Alleen DB5 (BR 24). DBB9 is data[7] bij de huidige Plc.Start van 2.
            int offset = 9 - _settings.PlcStart;
            if (dbNumber != 5 || offset < 0 || offset >= data.Length)
                return;

            byte volume = data[offset];
            if (!_lastVolume.HasValue)
            {
                _lastVolume = volume;
                _log.Info($"DB{dbNumber}.DBB9: beginvolume = {volume}. Wachten op wijziging.");
                return;
            }

            // Eén opdracht tegelijk. Na een reeks wijzigingen telt de nieuwste PLC-waarde.
            if (!_volumeTask.IsCompleted || volume == _lastVolume.Value)
                return;

            _lastVolume = volume;
            _volumeTask = SendVolumeAsync(dbNumber, volume, cancellationToken);
        }

        private async Task SendVolumeAsync(int dbNumber, byte volume, CancellationToken token)
        {
            try
            {
                await _trainController.SetVolumeAsync(dbNumber, volume, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                _log.Info("Volumetaak gestopt.");
            }
            catch (Exception ex)
            {
                _log.Error($"DB{dbNumber}: volumefout bij waarde {volume}. {ex.Message}");
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            await _volumeTask.ConfigureAwait(false);
            _plcReader.Disconnect();
            await _trainController.DisconnectAsync(cancellationToken).ConfigureAwait(false);
            _log.Info("Synchronisatie gestopt. PLC disconnected.");
        }
    }
}
