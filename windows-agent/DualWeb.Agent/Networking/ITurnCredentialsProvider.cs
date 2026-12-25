using DualWeb.Agent.Configuration;

namespace DualWeb.Agent.Networking;

public interface ITurnCredentialsProvider
{
    IReadOnlyList<IceServerOption> GetIceServersForSession(string sessionTokenPrefix);
}
