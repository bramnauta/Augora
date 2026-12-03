"""The Augora integration: every Augora player becomes a media player entity."""

from __future__ import annotations

from typing import Any

from homeassistant.config_entries import ConfigEntry
from homeassistant.const import Platform
from homeassistant.core import HomeAssistant
from homeassistant.exceptions import ConfigEntryAuthFailed, ConfigEntryNotReady
from homeassistant.helpers import config_validation as cv
from homeassistant.helpers.aiohttp_client import async_get_clientsession
from homeassistant.helpers.dispatcher import async_dispatcher_send
from homeassistant.helpers.typing import ConfigType

from .api import AugoraAuthError, AugoraClient, AugoraError, AugoraEvents
from .artwork import AugoraArtworkView
from .const import (
    CONF_TOKEN,
    CONF_URL,
    DOMAIN,
    EVENT_NEW_PODCAST_EPISODE,
    SIGNAL_NEW_PLAYER,
    SIGNAL_PLAYER_UPDATED,
    SIGNAL_QUEUE_UPDATED,
)
from .services import async_register_services

PLATFORMS = [Platform.MEDIA_PLAYER, Platform.SWITCH]

CONFIG_SCHEMA = cv.config_entry_only_config_schema(DOMAIN)

type AugoraConfigEntry = ConfigEntry[AugoraHub]


class AugoraHub:
    """The players of one Augora server, kept current by the event hub."""

    def __init__(self, hass: HomeAssistant, entry: ConfigEntry, client: AugoraClient) -> None:
        self.hass = hass
        self.entry = entry
        self.client = client
        self.players: dict[str, dict[str, Any]] = {}
        self.queues: dict[str, dict[str, Any]] = {}
        self.connected = False
        self.events = AugoraEvents(async_get_clientsession(hass), client, self._handle_event, self._on_connected)

    async def async_refresh(self) -> None:
        for player in await self.client.get_players():
            self._update_player(player)

    async def _on_connected(self) -> None:
        # Changes made while disconnected were missed: fetch everything once.
        self.connected = True
        await self.async_refresh()

    def _handle_event(self, target: str, arguments: list[Any]) -> None:
        if target == "PlayerUpdated" and arguments:
            self._update_player(arguments[0])
        elif target == "PlayerRemoved" and arguments:
            player = self.players.get(arguments[0])
            if player:
                player["available"] = False
                async_dispatcher_send(self.hass, SIGNAL_PLAYER_UPDATED.format(arguments[0]))
        elif target == "QueueUpdated" and arguments:
            queue = arguments[0]
            self.queues[queue["playerId"]] = queue
            async_dispatcher_send(self.hass, SIGNAL_QUEUE_UPDATED.format(queue["playerId"]))
        elif target == "PodcastEpisodeAdded" and arguments:
            episode = arguments[0]
            self.hass.bus.async_fire(EVENT_NEW_PODCAST_EPISODE, {"entry_id": self.entry.entry_id, **episode})
        elif target == "Disconnected":
            self.connected = False
            for player_id in self.players:
                async_dispatcher_send(self.hass, SIGNAL_PLAYER_UPDATED.format(player_id))

    def _update_player(self, player: dict[str, Any]) -> None:
        is_new = player["id"] not in self.players
        self.players[player["id"]] = player
        if is_new:
            async_dispatcher_send(self.hass, SIGNAL_NEW_PLAYER.format(self.entry.entry_id), player["id"])
        else:
            async_dispatcher_send(self.hass, SIGNAL_PLAYER_UPDATED.format(player["id"]))


async def async_setup(hass: HomeAssistant, config: ConfigType) -> bool:
    """The search and browse services, which belong to the integration rather than to one server."""
    async_register_services(hass)
    hass.http.register_view(AugoraArtworkView(hass))
    return True


async def async_setup_entry(hass: HomeAssistant, entry: AugoraConfigEntry) -> bool:
    client = AugoraClient(async_get_clientsession(hass), entry.data[CONF_URL], entry.data[CONF_TOKEN])
    hub = AugoraHub(hass, entry, client)
    try:
        await hub.async_refresh()
    except AugoraAuthError as err:
        raise ConfigEntryAuthFailed(str(err)) from err
    except AugoraError as err:
        raise ConfigEntryNotReady(str(err)) from err

    entry.runtime_data = hub
    await hass.config_entries.async_forward_entry_setups(entry, PLATFORMS)
    hub.events.start()
    return True


async def async_unload_entry(hass: HomeAssistant, entry: AugoraConfigEntry) -> bool:
    await entry.runtime_data.events.stop()
    return await hass.config_entries.async_unload_platforms(entry, PLATFORMS)
