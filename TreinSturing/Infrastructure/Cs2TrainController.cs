using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace TreinSturing.Infrastructure
{
    public sealed class Cs2TrainController : TreinSturing.Domain.ITrainController
    {
        private readonly string _host;
        private readonly int _port;
        private readonly ILogSink _log;

        private UdpClient _udp;
        private IPEndPoint _remote;

        // Kies een vaste, unieke node UID voor jouw app.
        // Die gebruik je alleen voor hash-opbouw.
        private const uint MyNodeUid = 0x43533201;

        public Cs2TrainController(string host, int port, ILogSink log)
        {
            _host = host;
            _port = port;
            _log = log;
        }

        private uint GetLocId(int locoAddress)
        {
            switch (locoAddress)
            {
                case 24:
                    return 0x4005;
                case 75:
                    return 0x4006;
                default:
                    _log.Info($"Onbekende locomotief: {locoAddress}");
                    return 0;
            }   
        }

        public Task ConnectAsync(CancellationToken cancellationToken)
        {
            if (_udp != null)
                return Task.CompletedTask;

            _udp = new UdpClient();
            _remote = new IPEndPoint(IPAddress.Parse(_host), _port);

            _log.Info($"CS2 UDP klaar voor {_host}:{_port}");
            return Task.CompletedTask;
        }

        // Alleen geldig voor de uitgelezen BR 24 (mfx 0x4005).
        // Blok 300 = 01 08, parameter 301 = 10 LL. LL staat op index 1.
        public async Task SetVolumeAsync(int locoAddress, byte volume, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (locoAddress != 24 || GetLocId(locoAddress) != 0x4005)
                return;

            if (_udp == null)
                await ConnectAsync(cancellationToken).ConfigureAwait(false);

            const int address = (1 << 10) | 301;
            ushort hash = GenerateHash(MyNodeUid);
            byte[] packet =
            {
                0x00, 0x10, (byte)(hash >> 8), (byte)(hash & 255), 0x08,
                0x00, 0x00, 0x40, 0x05, (byte)(address >> 8), (byte)(address & 255),
                volume, 0x80
            };

            // Open de antwoordpoort vóór verzending, alleen voor deze opdracht.
            using (var receiver = new UdpClient(15730))
            {
                var target = _remote;
                cancellationToken.ThrowIfCancellationRequested();
                await _udp.SendAsync(packet, packet.Length, target).ConfigureAwait(false);
                _log.Info($"CS2 TX -> loc=24, volume={volume}, CV301[1], hex={BitConverter.ToString(packet)}");

                var timer = System.Diagnostics.Stopwatch.StartNew();
                while (timer.ElapsedMilliseconds < 5000)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (receiver.Available == 0)
                    {
                        await Task.Delay(25, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                    var result = await receiver.ReceiveAsync().ConfigureAwait(false);
                    byte[] p = result.Buffer;
                    if (!result.RemoteEndPoint.Address.Equals(target.Address) ||
                        p.Length != 13 || (p[0] & 1) != 0 || p[1] != 0x11 || p[4] != 8)
                        continue;

                    // Antwoord moet loc, CV, index en gevraagde waarde bevatten.
                    bool matches = true;
                    for (int i = 5; i <= 11; i++)
                        if (p[i] != packet[i]) matches = false;
                    if (!matches) continue;

                    bool written = (p[12] & 0x80) != 0;
                    bool verified = (p[12] & 0x40) != 0;
                    _log.Info($"CS2 RX loc=24, volume={volume}, schrijven bevestigd={written}, " +
                              $"verificatie={verified}, resultaat=0x{p[12]:X2}");
                    return;
                }
                _log.Info($"Loc 24: volume {volume} verzonden, geen bevestiging binnen 5 s.");
            }
        }

        public Task DisconnectAsync(CancellationToken cancellationToken)
        {
            try { _udp?.Dispose(); } catch { }
            _udp = null;
            _remote = null;
            _log.Info("CS2 UDP disconnected.");
            return Task.CompletedTask;
        }

        public async Task SetSpeedAsync(int locoAddress, byte rawSpeed, CancellationToken cancellationToken)
        {
            if (_udp == null)
                await ConnectAsync(cancellationToken).ConfigureAwait(false);

            // Eerste werkende versie: ga uit van MM2-locadressen.
            //uint locId = (uint)locoAddress;

            uint locId = GetLocId(locoAddress);

            if (locId == 0)
                return;

            // Oude PLC-waarde zat effectief in 0..31.
            int oldScale = rawSpeed & 0x1F;

            // Nieuwe CS2-schaal is 0..1000.
            ushort cs2Speed = (ushort)Math.Round(oldScale * 1000.0 / 31.0);

            byte[] packet = BuildSpeedPacket(locId, cs2Speed);

            await _udp.SendAsync(packet, packet.Length, _remote).ConfigureAwait(false);

            _log.Info($"CS2 TX -> loc={locoAddress}, locId=0x{locId:X8}, raw={rawSpeed}, speed={cs2Speed}, hex={BitConverter.ToString(packet)}");
        }

        public async Task SetDirectionAsync(
    int locoAddress,
    byte direction,
    CancellationToken cancellationToken)
        {
            if (direction == 0 || direction > 2)
                return;

            if (_udp == null)
                await ConnectAsync(cancellationToken).ConfigureAwait(false);

            uint locId = GetLocId(locoAddress);

            if (locId == 0)
                return;

            byte[] packet = BuildDirectionPacket(locId, direction);

            await _udp.SendAsync(packet, packet.Length, _remote)
                .ConfigureAwait(false);

            _log.Info($"CS2 TX -> loc={locoAddress}, " +
                      $"richting={direction}, " +
                      $"hex={BitConverter.ToString(packet)}");
        }

        public async Task SetFunctionAsync(
    int locoAddress,
    byte function,
    bool enabled,
    CancellationToken cancellationToken)
        {
            if (function > 31)
                return;

            if (_udp == null)
                await ConnectAsync(cancellationToken).ConfigureAwait(false);

            uint locId = GetLocId(locoAddress);

            if (locId == 0)
                return;

            byte[] packet = BuildFunctionPacket(
                locId, function, enabled);

            await _udp.SendAsync(packet, packet.Length, _remote)
                .ConfigureAwait(false);

            _log.Info($"CS2 TX -> loc={locoAddress}, " +
                      $"F{function}={enabled}, " +
                      $"hex={BitConverter.ToString(packet)}");
        }

        private static byte[] BuildSpeedPacket(uint locId, ushort speed)
        {
            ushort hash = GenerateHash(MyNodeUid);

            // command 0x04 -> CAN-ID command part 0x08 volgens protocolvoorbeelden
            uint canId = ((uint)0x04 << 17) | hash;

            byte[] packet = new byte[13];

            // 4 bytes CAN-ID big-endian
            packet[0] = (byte)((canId >> 24) & 0xFF);
            packet[1] = (byte)((canId >> 16) & 0xFF);
            packet[2] = (byte)((canId >> 8) & 0xFF);
            packet[3] = (byte)(canId & 0xFF);

            // DLC = 6
            packet[4] = 0x06;

            // data[0..3] = Loc-ID big-endian
            packet[5] = (byte)((locId >> 24) & 0xFF);
            packet[6] = (byte)((locId >> 16) & 0xFF);
            packet[7] = (byte)((locId >> 8) & 0xFF);
            packet[8] = (byte)(locId & 0xFF);

            // data[4..5] = snelheid big-endian
            packet[9] = (byte)((speed >> 8) & 0xFF);
            packet[10] = (byte)(speed & 0xFF);

            // data[6..7] padding
            packet[11] = 0x00;
            packet[12] = 0x00;

            return packet;
        }

        private static byte[] BuildDirectionPacket(
    uint locId, byte direction)
        {
            ushort hash = GenerateHash(MyNodeUid);
            uint canId = ((uint)0x05 << 17) | hash;

            byte[] packet = new byte[13];

            // CAN-ID
            packet[0] = (byte)(canId >> 24);
            packet[1] = (byte)(canId >> 16);
            packet[2] = (byte)(canId >> 8);
            packet[3] = (byte)canId;

            // DLC
            packet[4] = 0x05;

            // Loc-ID
            packet[5] = (byte)(locId >> 24);
            packet[6] = (byte)(locId >> 16);
            packet[7] = (byte)(locId >> 8);
            packet[8] = (byte)locId;

            // Rijrichting
            packet[9] = direction;

            return packet;
        }

        private static byte[] BuildFunctionPacket(
    uint locId, byte function, bool enabled)
        {
            ushort hash = GenerateHash(MyNodeUid);
            uint canId = ((uint)0x06 << 17) | hash;

            byte[] packet = new byte[13];

            // CAN-ID
            packet[0] = (byte)(canId >> 24);
            packet[1] = (byte)(canId >> 16);
            packet[2] = (byte)(canId >> 8);
            packet[3] = (byte)canId;

            // DLC
            packet[4] = 0x06;

            // Loc-ID
            packet[5] = (byte)(locId >> 24);
            packet[6] = (byte)(locId >> 16);
            packet[7] = (byte)(locId >> 8);
            packet[8] = (byte)locId;

            // Functienummer en status
            packet[9] = function;
            packet[10] = enabled ? (byte)1 : (byte)0;

            return packet;
        }

        private static ushort GenerateHash(uint uid)
        {
            ushort high = (ushort)(uid >> 16);
            ushort low = (ushort)(uid & 0xFFFF);
            ushort x = (ushort)(high ^ low);

            // Veelgebruikte implementatie van de hash-encoding voor CS2 CAN
            return (ushort)((((x << 3) & 0xFF00) | 0x0300) | (x & 0x007F));
        }
    }
}