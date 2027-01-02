using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace Fleet.Agent;

/// <summary>
/// Where the agent's own HTTP endpoints (<c>/health</c>, <c>/status</c>, <c>/cancel</c>) listen. An agent
/// in its own container needs no setting. Agents that share one loopback each get a port:
/// <c>Agent:ControlPort</c>, and <c>Agent:ControlListenAddress</c> to stay on that loopback.
/// </summary>
internal static class ControlListener
{
    private const int DefaultPort = 8080;

    /// <summary>
    /// Sets the listener up. Returns why the settings cannot be used, or null; the fault names the
    /// setting, never its value.
    /// </summary>
    public static string? Configure(IWebHostBuilder web, IConfiguration configuration)
    {
        var (givenPort, givenAddress) = (configuration["Agent:ControlPort"], configuration["Agent:ControlListenAddress"]);
        if (string.IsNullOrWhiteSpace(givenPort) && string.IsNullOrWhiteSpace(givenAddress))
        {
            // Keep the container-network control listener when the private loopback app is enabled.
            // Without that app the host listens where ASPNETCORE_* says, as it always did.
            if (configuration.GetValue<bool>("Journal:FilesEnabled") || configuration.GetValue<bool>("Journal:SendEnabled"))
                web.ConfigureKestrel(options => options.ListenAnyIP(DefaultPort));
            return null;
        }

        var port = DefaultPort;
        if (!string.IsNullOrWhiteSpace(givenPort)
            && (!int.TryParse(givenPort.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535))
            return "Agent:ControlPort is not a port (1 to 65535).";
        IPAddress? address = null;
        if (!string.IsNullOrWhiteSpace(givenAddress) && !IPAddress.TryParse(givenAddress.Trim(), out address))
            return "Agent:ControlListenAddress is not an IP address.";

        web.ConfigureKestrel(options =>
        {
            if (address is null) options.ListenAnyIP(port);
            else options.Listen(address, port);
        });
        return null;
    }
}
