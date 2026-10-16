namespace SecondMonitor.Agent.Session;

public enum SessionState
{
    Disconnected = 0,
    Authenticating = 1,
    Authorized = 2,
    Negotiating = 3,
    Connected = 4,
    Recovering = 5,
    Revoked = 6,
    Expired = 7,
    Failed = 8
}
