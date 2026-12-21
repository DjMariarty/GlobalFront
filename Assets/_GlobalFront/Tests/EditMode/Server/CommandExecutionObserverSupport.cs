using GlobalFront.Core.Commands;
using GlobalFront.Server;

namespace GlobalFront.Tests.EditMode.Server
{
    /// <summary>
    /// Audit finding 03 (P0), subpackage 1B: allocation-free test observer of
    /// deferred-command execution. Acceptance (a None CommandAck) only books a
    /// command into the schedule; this observer records the dynamic execution
    /// result at T so tests can assert the exact refusal reason. It keeps a
    /// fixed ring (no unbounded history) and allocates only at construction —
    /// <see cref="OnCommandExecuted"/> stores a struct by value, no boxing.
    /// </summary>
    public sealed class RecordingExecutionObserver : ICommandExecutionObserver
    {
        private const int RingCapacity = 64;

        private readonly CommandExecutionResult[] _ring = new CommandExecutionResult[RingCapacity];

        private int _count;

        public CommandExecutionResult Last { get; private set; }

        public int Count => _count;

        public void OnCommandExecuted(in CommandExecutionResult result)
        {
            Last = result;
            _ring[_count % RingCapacity] = result;
            _count++;
        }

        /// <summary>Most recent execution result for a sequence number, if recorded.</summary>
        public bool TryFind(uint sequence, out CommandExecutionResult result)
        {
            var recorded = _count < RingCapacity ? _count : RingCapacity;
            for (var offset = 0; offset < recorded; offset++)
            {
                var index = (_count - 1 - offset) % RingCapacity;
                if (_ring[index].Sequence == sequence)
                {
                    result = _ring[index];
                    return true;
                }
            }

            result = default;
            return false;
        }

        /// <summary>Most recent execution result for a player value, if recorded.</summary>
        public bool TryFindPlayer(uint playerValue, out CommandExecutionResult result)
        {
            var recorded = _count < RingCapacity ? _count : RingCapacity;
            for (var offset = 0; offset < recorded; offset++)
            {
                var index = (_count - 1 - offset) % RingCapacity;
                if (_ring[index].Player.Value == playerValue)
                {
                    result = _ring[index];
                    return true;
                }
            }

            result = default;
            return false;
        }

        public void Reset()
        {
            _count = 0;
            Last = default;
        }
    }
}