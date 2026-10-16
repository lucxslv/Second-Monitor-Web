using System.Security.Cryptography;
using System.Text;

namespace SecondMonitor.Agent.Session;

public sealed class PairingPinManager
{
    private readonly object _sync = new();
    private readonly TimeSpan _pinLifetime;
    private string? _activePin;
    private DateTimeOffset _expiresAtUtc;

    public PairingPinManager(TimeSpan pinLifetime)
    {
        if (pinLifetime <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(pinLifetime));
        }

        _pinLifetime = pinLifetime;
    }

    public string GenerateNewPin(DateTimeOffset nowUtc)
    {
        lock (_sync)
        {
            int value = RandomNumberGenerator.GetInt32(0, 1_000_000);
            _activePin = value.ToString("D6");
            _expiresAtUtc = nowUtc.Add(_pinLifetime);
            return _activePin;
        }
    }

    public string? GetActivePin(DateTimeOffset nowUtc)
    {
        lock (_sync)
        {
            if (_activePin is null || nowUtc >= _expiresAtUtc)
            {
                _activePin = null;
                return null;
            }

            return _activePin;
        }
    }

    public DateTimeOffset? GetActivePinExpiration(DateTimeOffset nowUtc)
    {
        lock (_sync)
        {
            if (_activePin is null || nowUtc >= _expiresAtUtc)
            {
                _activePin = null;
                return null;
            }

            return _expiresAtUtc;
        }
    }

    public void InvalidateActivePin()
    {
        lock (_sync)
        {
            _activePin = null;
            _expiresAtUtc = DateTimeOffset.MinValue;
        }
    }

    public bool TryConsumePin(string? candidatePin, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(candidatePin))
        {
            return false;
        }

        lock (_sync)
        {
            if (_activePin is null || nowUtc >= _expiresAtUtc)
            {
                _activePin = null;
                return false;
            }

            string normalized = candidatePin.Trim();
            if (normalized.Length != _activePin.Length)
            {
                return false;
            }

            byte[] expectedBytes = Encoding.UTF8.GetBytes(_activePin);
            byte[] actualBytes = Encoding.UTF8.GetBytes(normalized);

            bool matches = CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
            if (matches)
            {
                // One-Time PIN: invalidate immediately after successful pairing
                _activePin = null;
                _expiresAtUtc = DateTimeOffset.MinValue;
            }

            return matches;
        }
    }
}
