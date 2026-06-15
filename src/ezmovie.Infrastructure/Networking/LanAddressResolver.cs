using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace ezmovie.Infrastructure.Networking;

public sealed class LanAddressResolver
{
    public string ResolvePreferredIpv4()
    {
        var candidates = new List<(IPAddress Address, int Score)>();

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }

            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            var props = nic.GetIPProperties();
            var ipv4Addresses = props.UnicastAddresses
                .Select(a => a.Address)
                .Where(a =>
                    a.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.IsLoopback(a) &&
                    !IsApipa(a));

            foreach (var address in ipv4Addresses)
            {
                var hasIpv4Gateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork);
                var score = ScoreCandidate(nic, address, hasIpv4Gateway);
                candidates.Add((address, score));
            }
        }

        var bestCandidate = candidates
            .OrderByDescending(candidate => candidate.Score)
            .FirstOrDefault();

        if (bestCandidate.Address is not null)
        {
            return bestCandidate.Address.ToString();
        }

        return "127.0.0.1";
    }

    private static int ScoreCandidate(NetworkInterface nic, IPAddress address, bool hasIpv4Gateway)
    {
        var score = 0;
        var isPrivate = IsPrivateIpv4(address);
        var isVirtualLike = IsVirtualLikeAdapter(nic);

        if (isPrivate)
        {
            score += 400;
        }

        if (hasIpv4Gateway)
        {
            score += 300;
        }

        if (!isVirtualLike)
        {
            score += 220;
        }

        if (nic.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet)
        {
            score += 120;
        }
        else if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
        {
            score += 100;
        }

        if (nic.Speed > 0)
        {
            score += (int)Math.Clamp(nic.Speed / 1_000_000, 0, 80);
        }

        return score;
    }

    private static bool IsApipa(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes is [169, 254, ..];
    }

    private static bool IsPrivateIpv4(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes switch
        {
            [10, ..] => true,
            [172, >= 16 and <= 31, ..] => true,
            [192, 168, ..] => true,
            _ => false
        };
    }

    private static bool IsVirtualLikeAdapter(NetworkInterface nic)
    {
        var text = $"{nic.Name} {nic.Description}".ToLowerInvariant();
        return text.Contains("virtual") ||
               text.Contains("hyper-v") ||
               text.Contains("vmware") ||
               text.Contains("virtualbox") ||
               text.Contains("vbox") ||
               text.Contains("vethernet") ||
               text.Contains("wsl") ||
               text.Contains("docker") ||
               text.Contains("tailscale") ||
               text.Contains("zerotier") ||
               text.Contains("wireguard") ||
               text.Contains("tap") ||
               text.Contains("tun") ||
               text.Contains("vpn");
    }
}
