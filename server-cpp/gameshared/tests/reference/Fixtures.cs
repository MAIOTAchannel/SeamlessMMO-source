namespace Seamless.ZoneProgress
{
    // Only needed by the linked Zone codec's event factory. Codec vectors construct events directly.
    sealed class ZoneOutboxIdentity
    {
        internal string UserId = "";
        internal long SessionEpoch = 0;
        internal string PlacementId = "";
        internal string ZoneId = "";
    }
}

