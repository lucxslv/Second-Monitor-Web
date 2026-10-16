namespace SecondMonitor.Agent.Networking;

public sealed class PendingIceCandidateQueue
{
    private readonly object _sync = new();
    private readonly int _maxCapacity;
    private readonly Queue<IceCandidateDto> _pending = new();
    private bool _isRemoteDescriptionSet;

    public PendingIceCandidateQueue(int maxCapacity = 64)
    {
        if (maxCapacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCapacity));
        }

        _maxCapacity = maxCapacity;
    }

    public bool IsRemoteDescriptionSet
    {
        get
        {
            lock (_sync)
            {
                return _isRemoteDescriptionSet;
            }
        }
    }

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _pending.Count;
            }
        }
    }

    /// <summary>
    /// Enfileira o candidato caso a RemoteDescription ainda não tenha sido aplicada.
    /// Retorna true se o candidato já pode ser entregue imediatamente ao RTCPeerConnection.
    /// </summary>
    public bool EnqueueOrReady(IceCandidateDto candidate, out IceCandidateDto? immediateCandidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        lock (_sync)
        {
            if (_isRemoteDescriptionSet)
            {
                immediateCandidate = candidate;
                return true;
            }

            if (_pending.Count < _maxCapacity)
            {
                _pending.Enqueue(candidate);
            }

            immediateCandidate = null;
            return false;
        }
    }

    public IReadOnlyList<IceCandidateDto> MarkRemoteDescriptionSetAndDrain()
    {
        lock (_sync)
        {
            _isRemoteDescriptionSet = true;
            if (_pending.Count == 0)
            {
                return Array.Empty<IceCandidateDto>();
            }

            var list = _pending.ToArray();
            _pending.Clear();
            return list;
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _isRemoteDescriptionSet = false;
            _pending.Clear();
        }
    }
}
