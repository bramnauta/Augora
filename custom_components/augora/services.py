"""Services of the integration itself: searching and browsing Augora, with the answer as the service response.

They give what the Augora API gives (items with uri, type, name, subtitle, imageUrl, isPlayable, isBrowsable, provider and
duration), so a script or another program can search and browse as the user of this integration without a token of its own.
"""

from __future__ import annotations

from typing import Any

import voluptuous as vol

from homeassistant.config_entries import ConfigEntryState
from homeassistant.core import HomeAssistant, ServiceCall, ServiceResponse, SupportsResponse
from homeassistant.exceptions import HomeAssistantError, ServiceValidationError
from homeassistant.helpers import config_validation as cv

from .api import AugoraAuthError, AugoraClient, AugoraError
from .const import ATTR_CONFIG_ENTRY_ID, ATTR_QUERY, ATTR_URI, DOMAIN, SERVICE_BROWSE, SERVICE_SEARCH

SEARCH_SCHEMA = vol.Schema({vol.Required(ATTR_QUERY): vol.All(cv.string, vol.Length(min=1, max=200)), vol.Optional(ATTR_CONFIG_ENTRY_ID): cv.string})
BROWSE_SCHEMA = vol.Schema({vol.Optional(ATTR_URI): cv.string, vol.Optional(ATTR_CONFIG_ENTRY_ID): cv.string})


def async_register_services(hass: HomeAssistant) -> None:
    async def search(call: ServiceCall) -> ServiceResponse:
        query = call.data[ATTR_QUERY].strip()
        if not query:
            raise ServiceValidationError("Give something to search for", translation_domain=DOMAIN, translation_key="empty_query")
        hub = _hub(hass, call)
        result = await _ask(hub, hub.client.search(query))
        return {**result, "items": [_item(hub.client, item) for item in result.get("items", [])]}

    async def browse(call: ServiceCall) -> ServiceResponse:
        hub = _hub(hass, call)
        result = await _ask(hub, hub.client.browse(call.data.get(ATTR_URI) or None))
        return {**result, "items": [_item(hub.client, item) for item in result.get("items", [])]}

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


async def _ask(hub: Any, request: Any) -> dict[str, Any]:
    try:
        return await request or {}
    except AugoraAuthError as err:
        hub.entry.async_start_reauth(hub.hass)
        raise HomeAssistantError(str(err)) from err
    except AugoraError as err:
        raise HomeAssistantError(str(err)) from err


def _item(client: AugoraClient, item: dict[str, Any]) -> dict[str, Any]:
    # Artwork of the server is relative to it; outside Augora it needs the full address.
    return {**item, "imageUrl": client.absolute_url(item.get("imageUrl"))}
