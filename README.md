# Aura

**Rich Presence hub for Discord.**

Aura runs in the background and shows what you're doing in other apps as your Discord status. Each app is supported by a plugin, installed from Aura's Marketplace tab. The official plugins, such as Stremio and AniList Sync, live in [AuraPlugins](https://github.com/Nyakaze/AuraPlugins); anyone can host more in a repo of their own. To build one, see [docs/PLUGINS.md](docs/PLUGINS.md).

The Watchlist tab shows what you watched, where it was synced and which shows are still airing. With AniList Sync, MyAnimeList Sync or Simkl Sync set up, you can also mark episodes and change a show's status there, on all your sites at once. The History also fills with what you watched before Aura, as far back as those sites know the dates.

Aura also keeps a private record of which games you play and what you watch, in `%LOCALAPPDATA%\AuraPresence\recap`. It never leaves your PC. To turn it off, close Aura and set `"saveRecap": false` in `settings.json` next to that folder.

Status: early development. See [docs/PLAN.md](docs/PLAN.md) for the design.
