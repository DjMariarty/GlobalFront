using GlobalFront.Client.Replication;
using GlobalFront.Server;

namespace GlobalFront.Client.Presentation
{
    /// <summary>
    /// Client-side access point for authoritative supply-dock depletion
    /// (audit subpackage 3B-2). Local loopback reads the authoritative
    /// <see cref="MatchServer"/> directly (no packet); remote sessions read
    /// the validated broadcast held by
    /// <see cref="ClientTransportReplicationBridge"/>. Unknown state returns
    /// false so presentation never displays a guessed reserve.
    /// </summary>
    public sealed class SupplyDockStateSource
    {
        private ClientTransportReplicationBridge _bridge;
        private MatchServer _localServer;
        private bool _localConfigured;

        public bool IsLocal => _localConfigured;

        public void ConfigureRemote(ClientTransportReplicationBridge bridge)
        {
            _bridge = bridge;
            _localConfigured = false;
            _localServer = null;
        }

        public void ConfigureLocal(MatchServer server)
        {
            _localServer = server;
            _localConfigured = server != null;
            _bridge = null;
        }

        public void Clear()
        {
            _bridge = null;
            _localServer = null;
            _localConfigured = false;
        }

        /// <summary>
        /// True when the authoritative depletion flag for stable dock
        /// <paramref name="dockIndex"/> is known. Sets <paramref name="depleted"/>
        /// when known; leaves it false when unknown.
        /// </summary>
        public bool TryGetDepleted(int dockIndex, out bool depleted)
        {
            depleted = false;
            if (_localConfigured && _localServer != null)
            {
                return _localServer.TryGetSupplyDockDepleted(dockIndex, out depleted);
            }

            if (_bridge != null)
            {
                return _bridge.TryGetSupplyDockDepleted(dockIndex, out depleted);
            }

            return false;
        }
    }
}
