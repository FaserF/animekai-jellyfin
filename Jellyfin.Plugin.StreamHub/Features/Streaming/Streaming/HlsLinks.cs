namespace Jellyfin.Plugin.StreamHub.Features.Streaming;

public sealed class HlsLinks
{
    public const int Limit = 20000;
    private readonly List<(Uri Url, bool Playlist)> links = [];
    private readonly Dictionary<Uri, int> known = [];
    private readonly Dictionary<string, int> slots = new(StringComparer.Ordinal);

    public int Add(Uri url, bool playlist, string? slot = null)
    {
        SafeHttp.ValidateOpen(url);
        if (url.OriginalString.Length > 4096)
        {
            throw new ProviderException("The stream playlist has an invalid address.");
        }

        lock (links)
        {
            if (slot is not null && slots.TryGetValue(slot, out var held))
            {
                if (links[held].Url != url)
                {
                    if (known.TryGetValue(links[held].Url, out var old) && old == held)
                    {
                        known.Remove(links[held].Url);
                    }

                    links[held] = (url, playlist);
                    known[url] = held;
                }

                return held;
            }

            if (slot is null && known.TryGetValue(url, out var existing))
            {
                return existing;
            }

            if (links.Count >= Limit)
            {
                throw new ProviderException("The stream playlist is too large.");
            }

            links.Add((url, playlist));
            var index = links.Count - 1;
            known.TryAdd(url, index);
            if (slot is not null)
            {
                slots[slot] = index;
            }

            return index;
        }
    }

    public int Count { get { lock (links) return links.Count; } }
    public int Known { get { lock (links) return known.Count; } }
    public Uri? Get(int index) { lock (links) return index >= 0 && index < links.Count ? links[index].Url : null; }
    public bool IsPlaylist(int index) { lock (links) return links[index].Playlist; }
}
