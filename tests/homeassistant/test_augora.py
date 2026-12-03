"""Runs the Augora integration in a real Home Assistant, with the Augora API replaced by fixed answers.

Home Assistant does not run on Windows; from the repository root, on Linux or in a container:

    pip install pytest-homeassistant-custom-component
    python -m pytest tests/homeassistant
"""

from unittest.mock import AsyncMock, patch

import pytest
from pytest_homeassistant_custom_component.common import MockConfigEntry

from homeassistant.config_entries import ConfigEntryState
from homeassistant.core import HomeAssistant
from homeassistant.exceptions import HomeAssistantError, ServiceValidationError

from custom_components.augora.api import AugoraAuthError, AugoraError

PLAYER = {"id": "p1", "name": "Keuken", "provider": "cast", "available": True, "state": "Idle", "features": "Volume"}
SEARCH = {
    "query": "queen",
    "items": [
        {"uri": "spotify:track:1", "type": "Track", "name": "Bohemian Rhapsody", "subtitle": "Queen", "imageUrl": "/api/artwork/a.jpg",
         "isPlayable": True, "isBrowsable": False, "provider": "spotify", "duration": "00:05:55"},
        {"uri": "spotify:artist:2", "type": "Artist", "name": "Queen", "subtitle": None, "imageUrl": "https://i.scdn.co/x",
         "isPlayable": False, "isBrowsable": True, "provider": "spotify", "duration": None},
    ],
    "errors": [],
}
BROWSE = {"uri": "tunein:folder:favorites", "title": "Favorieten", "items": [SEARCH["items"][0]]}


@pytest.fixture(autouse=True)
def auto_enable_custom_integrations(enable_custom_integrations):
    yield


@pytest.fixture
async def entry(hass: HomeAssistant):
    entry = MockConfigEntry(domain="augora", data={"url": "http://augora:4727", "token": "act_x"}, title="augora")
    entry.add_to_hass(hass)
    with (
        patch("custom_components.augora.api.AugoraClient.get_players", AsyncMock(return_value=[PLAYER])),
        patch("custom_components.augora.api.AugoraClient.get_queue", AsyncMock(return_value={"playerId": "p1", "shuffle": False, "repeat": "Off"})),
        patch("custom_components.augora.api.AugoraEvents.start"),
        patch("custom_components.augora.api.AugoraEvents.stop", AsyncMock()),
    ):
        assert await hass.config_entries.async_setup(entry.entry_id)
        await hass.async_block_till_done()
        entry.runtime_data.connected = True
        yield entry


async def test_search_gives_what_augora_gives_with_full_image_addresses(hass, entry):
    with patch("custom_components.augora.api.AugoraClient.search", AsyncMock(return_value=SEARCH)) as search:
        result = await hass.services.async_call("augora", "search", {"query": " queen "}, blocking=True, return_response=True)
    search.assert_awaited_once_with("queen")
    assert result["query"] == "queen"
    assert result["items"][0]["imageUrl"] == "http://augora:4727/api/artwork/a.jpg"
    assert result["items"][0]["duration"] == "00:05:55"
    assert result["items"][1]["imageUrl"] == "https://i.scdn.co/x"


async def test_browse_without_uri_asks_for_the_sources(hass, entry):
    with patch("custom_components.augora.api.AugoraClient.browse", AsyncMock(return_value=BROWSE)) as browse:
        result = await hass.services.async_call("augora", "browse", {}, blocking=True, return_response=True)
        await hass.services.async_call("augora", "browse", {"uri": "tunein:folder:favorites"}, blocking=True, return_response=True)
    assert browse.await_args_list[0].args == (None,)
    assert browse.await_args_list[1].args == ("tunein:folder:favorites",)
    assert result["title"] == "Favorieten"


async def test_search_needs_a_response(hass, entry):
    with pytest.raises(ServiceValidationError):
        await hass.services.async_call("augora", "search", {"query": "queen"}, blocking=True)


async def test_search_with_only_spaces_is_refused(hass, entry):
    with pytest.raises(ServiceValidationError):
        await hass.services.async_call("augora", "search", {"query": "   "}, blocking=True, return_response=True)


async def test_unknown_server_is_refused(hass, entry):
    with pytest.raises(ServiceValidationError):
        await hass.services.async_call("augora", "search", {"query": "q", "config_entry_id": "nope"}, blocking=True, return_response=True)


async def test_a_rejected_token_starts_reauth(hass, entry):
    with patch("custom_components.augora.api.AugoraClient.search", AsyncMock(side_effect=AugoraAuthError("The API token was rejected", status=401))):
        with pytest.raises(HomeAssistantError):
            await hass.services.async_call("augora", "search", {"query": "q"}, blocking=True, return_response=True)
    await hass.async_block_till_done()
    flows = hass.config_entries.flow.async_progress()
    assert any(f["context"].get("source") == "reauth" for f in flows)


async def test_search_media_filters_on_media_class(hass, entry):
    entity_id = next(iter(hass.states.async_entity_ids("media_player")))
    with patch("custom_components.augora.api.AugoraClient.search", AsyncMock(return_value=SEARCH)):
        result = await hass.services.async_call(
            "media_player", "search_media", {"entity_id": entity_id, "search_query": "queen", "media_filter_classes": ["artist"]},
            blocking=True, return_response=True,
        )
    results = result[entity_id].as_dict()["result"]
    assert [r["media_content_id"] for r in results] == ["spotify:artist:2"]
    assert results[0]["media_class"] == "artist"


async def test_play_media_when_every_account_is_in_use(hass, entry):
    entity_id = next(iter(hass.states.async_entity_ids("media_player")))
    busy = AugoraError("busy", code="spotify_no_free_account", status=409, details={"holders": [{"accountName": "Bram", "playerName": "Keuken"}]})
    with patch("custom_components.augora.api.AugoraClient.play", AsyncMock(side_effect=busy)):
        with pytest.raises(HomeAssistantError, match="All Spotify accounts are in use"):
            await hass.services.async_call(
                "media_player", "play_media",
                {"entity_id": entity_id, "media_content_id": "spotify:track:1", "media_content_type": "music"}, blocking=True,
            )


async def test_play_media_passes_enqueue_and_autoplay(hass, entry):
    entity_id = next(iter(hass.states.async_entity_ids("media_player")))
    with patch("custom_components.augora.api.AugoraClient.play", AsyncMock(return_value={})) as play:
        await hass.services.async_call(
            "media_player", "play_media",
            {"entity_id": entity_id, "media_content_id": "spotify:track:1", "media_content_type": "music", "enqueue": "replace",
             "extra": {"autoplay": True}},
            blocking=True,
        )
    play.assert_awaited_once_with("p1", "spotify:track:1", "Replace", True)


async def test_unload(hass, entry):
    assert entry.state is ConfigEntryState.LOADED
