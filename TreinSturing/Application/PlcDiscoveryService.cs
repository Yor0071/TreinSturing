using System;
using System.Collections.Generic;
using TreinSturing.Configuration;
using TreinSturing.Infrastructure;

namespace TreinSturing.Application
{
    public sealed class PlcDiscoveryService
    {
        // Technische grens voor een mfx-adres. Geen lijst met geselecteerde DB's.
        public static bool IsLocomotiveDb(int dbNumber)
        {
            return dbNumber >= 1 && dbNumber <= 0x3FFF;
        }

        private readonly IPlcReader _plcReader;
        private readonly AppSettings _settings;

        public PlcDiscoveryService(IPlcReader plcReader, AppSettings settings)
        {
            _plcReader = plcReader;
            _settings = settings;
        }

        public IReadOnlyList<int> DiscoverLocomotiveDbs()
        {
            var result = new List<int>();

            // Controleer bij iedere Run het volledige ingestelde bereik.
            int first = Math.Max(1, _settings.DbScanStart);
            int last = Math.Min(0x3FFF, _settings.DbScanEnd);
            for (int dbNumber = first; dbNumber <= last; dbNumber++)
            {
                try
                {
                    var bytes = _plcReader.ReadDbBytes(dbNumber, _settings.PlcStart, _settings.PlcLength);
                    if (bytes == null || bytes.Length < _settings.PlcLength) continue;
                    result.Add(dbNumber);
                }
                catch
                {
                    // DB bestaat niet of is niet leesbaar.
                }
            }

            return result;
        }
    }
}

