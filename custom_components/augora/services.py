"""Services of the integration itself: searching and browsing Augora, with the answer as the service response.

They give what the Augora API gives (items with uri, type, name, subtitle, imageUrl, isPlayable, isBrowsable, provider and
duration), so a script or another program can search and browse without a token of its own. With as_user (for a token that may
act on behalf of others) they search as that user: their Spotify account and podcasts.
"""

from __future__ import annotations

from typing import Any

import voluptuous as vol

from homeassistant.config_entries import ConfigEntryState
from homeassistant.core import HomeAssistant, ServiceCall, ServiceResponse, SupportsResponse
from homeassistant.exceptions import ServiceValidationError
from homeassistant.helpers import config_validation as cv

from .api import AugoraError
from .artwork import artwork_path
from .const import ATTR_AS_USER, ATTR_CONFIG_ENTRY_ID, ATTR_QUERY, ATTR_URI, DOMAIN, SERVICE_BROWSE, SERVICE_SEARCH
from .errors import raise_error

AS_USER = vol.All(cv.string, vol.Length(min=1, max=256))
SEARCH_SCHEMA = vol.Schema(
    {vol.Required(ATTR_QUERY): vol.All(cv.string, vol.Length(min=1, max=200)), vol.Optional(ATTR_AS_USER): AS_USER, vol.Optional(ATTR_CONFIG_ENTRY_ID): cv.string}
)
BROWSE_SCHEMA = vol.Schema({vol.Optional(ATTR_URI): cv.string, vol.Optional(ATTR_AS_USER): AS_USER, vol.Optional(ATTR_CONFIG_ENTRY_ID): cv.string})


def async_register_services(hass: HomeAssistant) -> None:
    async def search(call: ServiceCall) -> ServiceResponse:
        query = call.data[ATTR_QUERY].strip()
        if not query:
            raise ServiceValidationError("Give something to search for", translation_domain=DOMAIN, translation_key="empty_query")
        hub = _hub(hass, call)
        as_user = call.data.get(ATTR_AS_USER)
        try:
            result = await hub.client.search(query, as_user) or {}
        except AugoraError as err:
            raise_error(hub, err, as_user)
        return _with_artwork(hub, result)

    async def browse(call: ServiceCall) -> ServiceResponse:
        hub = _hub(hass, call)
        as_user = call.data.get(ATTR_AS_USER)
        try:
            result = await hub.client.browse(call.data.get(ATTR_URI) or None, as_user) or {}
        except AugoraError as err:
            raise_error(hub, err, as_user)
        return _with_artwork(hub, result)

    hass.services.async_register(DOMAIN, SERVICE_SEARCH, search, schema=SEARCH_SCHEMA, supports_response=SupportsResponse.ONLY)
    hass.services.async_register(DOMAIN, SERVICE_BROWSE, browse, schema=BROWSE_SCHEMA, supports_response=SupportsResponse.ONLY)


def _hub(hass: HomeAssistant, call: ServiceCall) -> Any:
    """The server the call names; without a name the only one that is loaded."""
    entry_id = call.data.get(ATTR_CONFIG_ENTRY_ID)
    entries = [e for e in hass.config_entries.async_entries(DOMAIN) if e.state is ConfigEntryState.LOADED]
    if entry_id:
        entries = [e for e in entries if e.entry_id == entry_id]
    if len(entries) != 1:
        raise ServiceValidationError(
            "No loaded Augora server, or more than one: give config_entry_id",
            translation_domain=DOMAIN,
            translation_key="no_server" if not entries else "which_server",
        )
    return entries[0].runtime_data


def _with_artwork(hub: Any, result: dict[str, Any]) -> dict[str, Any]:
    # Artwork of local music is on Augora; it is given as an address on Home Assistant, so a client needs nothing but Home Assistant.
    items = [{**item, "imageUrl": artwork_path(hub.entry.entry_id, hub.client, item.get("imageUrl"))} for item in result.get("items", [])]
    return {**result, "items": items}
