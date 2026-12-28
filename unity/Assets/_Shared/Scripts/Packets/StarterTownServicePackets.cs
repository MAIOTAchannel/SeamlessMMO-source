namespace NetworkPackets.StarterTown
{
    /// <summary>A nearby, placed service point was selected through the normal world interaction UI.</summary>
    public sealed class StarterTownServiceEnterRequestPacket
    {
        public string SessionId { get; set; } = string.Empty;
        public string RequestId { get; set; } = string.Empty;
        public string PointId { get; set; } = string.Empty;
        public int ZoneId { get; set; }
        public string BootLifecycleId { get; set; } = string.Empty;
        public string BindingNonce { get; set; } = string.Empty;
    }

    /// <summary>Gateway asks the current authoritative Zone to validate a service interaction.</summary>
    public sealed class StarterTownServiceValidateRequestPacket
    {
        public string SessionId { get; set; } = string.Empty;
        public string RequestId { get; set; } = string.Empty;
        public string PointId { get; set; } = string.Empty;
        public int TransferGeneration { get; set; }
        public int ZoneId { get; set; }
        public string ZoneName { get; set; } = string.Empty;
        public string ZoneManagerId { get; set; } = string.Empty;
        public long ZoneGeneration { get; set; }
        public string BootLifecycleId { get; set; } = string.Empty;
        public string BindingNonce { get; set; } = string.Empty;
    }

    /// <summary>Zone's answer is tied to the exact request and registered placement.</summary>
    public sealed class StarterTownServiceValidateResultPacket
    {
        public string SessionId { get; set; } = string.Empty;
        public string RequestId { get; set; } = string.Empty;
        public string PointId { get; set; } = string.Empty;
        public int TransferGeneration { get; set; }
        public int ZoneId { get; set; }
        public string ZoneName { get; set; } = string.Empty;
        public string ZoneManagerId { get; set; } = string.Empty;
        public long ZoneGeneration { get; set; }
        public string BootLifecycleId { get; set; } = string.Empty;
        public string BindingNonce { get; set; } = string.Empty;
        public bool Accepted { get; set; }
        public string Reason { get; set; } = string.Empty;
    }

    /// <summary>Only a matching current response can open the selected service UI.</summary>
    public sealed class StarterTownServiceEnterResultPacket
    {
        public string SessionId { get; set; } = string.Empty;
        public string RequestId { get; set; } = string.Empty;
        public string PointId { get; set; } = string.Empty;
        public int ZoneId { get; set; }
        public string BootLifecycleId { get; set; } = string.Empty;
        public string BindingNonce { get; set; } = string.Empty;
        public bool Accepted { get; set; }
        public string Reason { get; set; } = string.Empty;
    }
}
