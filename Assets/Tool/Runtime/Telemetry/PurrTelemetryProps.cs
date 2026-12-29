using System;
using System.Collections.Generic;

namespace PurrNet.Services.Telemetry
{
    public struct PurrTelemetryProps : IDisposable
    {
        Dictionary<string, object> _dict;

        public static PurrTelemetryProps Rent()
        {
            return new PurrTelemetryProps { _dict = new Dictionary<string, object>() };
        }

        public PurrTelemetryProps With(string key, object value)
        {
            _dict ??= new Dictionary<string, object>();
            _dict[key] = value;
            return this;
        }

        public object this[string key]
        {
            get => _dict?[key];
            set
            {
                _dict ??= new Dictionary<string, object>();
                _dict[key] = value;
            }
        }

        public int Count => _dict?.Count ?? 0;

        internal Dictionary<string, object> RawDictionary => _dict;

        public void Dispose()
        {
            _dict = null;
        }
    }
}
