"""The artwork of local music through Home Assistant, for clients that do not reach Augora itself."""

from __future__ import annotations

from http import HTTPStatus

from aiohttp import web

from homeassistant.components.http import HomeAssistantView
from homeassistant.config_entries import ConfigEntryState
from homeassistant.core import HomeAssistant

from .api import ARTWORK_PREFIX, AugoraClient
from .const import ARTWORK_VIEW_PATH, DOMAIN


def artwork_path(entry_id: str, client: AugoraClient, url: str | None) -> str | None:
    """The address on Home Assistant of artwork of Augora; other addresses (Spotify, TuneIn, podcasts) stay as they are."""
    if not url:
        return url
    path = url[len(client.base_url):] if url.startswith(client.base_url + "/") else url
    if path.startswith(ARTWORK_PREFIX) and "?" not in path:
        return ARTWORK_VIEW_PATH.format(entry_id=entry_id, token=path[len(ARTWORK_PREFIX):])
    return client.absolute_url(url)


class AugoraArtworkView(HomeAssistantView):
    """GET /api/augora/<entry id>/artwork/<token>, for a logged-in user or a long-lived token of Home Assistant."""

    url = "/api/augora/{entry_id}/artwork/{token}"
    name = "api:augora:artwork"
    requires_auth = True

    def __init__(self, hass: HomeAssistant) -> None:
        self.hass = hass

    async def get(self, request: web.Request, entry_id: str, token: str) -> web.Response:
        entry = self.hass.config_entries.async_get_entry(entry_id)
        if entry is None or entry.domain != DOMAIN or entry.state is not ConfigEntryState.LOADED:
            return web.Response(status=HTTPStatus.NOT_FOUND)
        artwork = await entry.runtime_data.client.get_artwork(token)
        if artwork is None:
            return web.Response(status=HTTPStatus.NOT_FOUND)
        data, content_type = artwork
        return web.Response(body=data, content_type=content_type, headers={"Cache-Control": "private, max-age=86400"})
