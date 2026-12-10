using System;
using RootPlugin = Jellyfin.Plugin.StreamHub.Plugin;

namespace Jellyfin.Plugin.StreamHub.Providers.Mediathek.Configuration;

/// <summary>
/// Implementation of <see cref="IConfigurationProvider"/> that retrieves the Mediathek configuration from the static <see cref="RootPlugin"/> instance.
/// </summary>
public class PluginConfigurationProvider : IConfigurationProvider
{
    /// <inheritdoc />
    public PluginConfiguration Configuration
    {
        get
        {
            if (RootPlugin.Instance?.Configuration?.Mediathek == null)
            {
                throw new InvalidOperationException("Plugin instance is not initialized.");
            }

            return RootPlugin.Instance.Configuration.Mediathek;
        }
    }

    /// <inheritdoc />
    public PluginConfiguration? ConfigurationOrNull => RootPlugin.Instance?.Configuration?.Mediathek;

    /// <inheritdoc />
    public void Update(PluginConfiguration config)
    {
        if (RootPlugin.Instance == null)
        {
            throw new InvalidOperationException("Plugin instance is not initialized.");
        }

        RootPlugin.Instance.Configuration.Mediathek = config;
        RootPlugin.Instance.SaveConfiguration();
        RootPlugin.RaiseConfigurationSaved();
    }

    /// <inheritdoc />
    public bool TryUpdate(PluginConfiguration config)
    {
        if (RootPlugin.Instance == null)
        {
            return false;
        }

        RootPlugin.Instance.Configuration.Mediathek = config;
        RootPlugin.Instance.SaveConfiguration();
        RootPlugin.RaiseConfigurationSaved();
        return true;
    }

    /// <inheritdoc />
    public void Save()
    {
        if (RootPlugin.Instance == null)
        {
            throw new InvalidOperationException("Plugin instance is not initialized.");
        }

        RootPlugin.Instance.SaveConfiguration();
        RootPlugin.RaiseConfigurationSaved();
    }

    /// <inheritdoc />
    public bool TrySave()
    {
        if (RootPlugin.Instance == null)
        {
            return false;
        }

        RootPlugin.Instance.SaveConfiguration();
        RootPlugin.RaiseConfigurationSaved();
        return true;
    }
}
