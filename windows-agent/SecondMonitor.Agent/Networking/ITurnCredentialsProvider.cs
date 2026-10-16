using SecondMonitor.Agent.Configuration;

namespace SecondMonitor.Agent.Networking;

public interface ITurnCredentialsProvider
{
    IReadOnlyList<IceServerOption> GetIceServersForSession(string sessionTokenPrefix);
}
