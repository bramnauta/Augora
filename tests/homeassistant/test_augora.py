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

from custom_components.augora.api import AugoraAuthError, AugoraError, ON_BEHALF_HEADER

PLAYER = {"id": "p1", "name": "Keuken", "provider": "cast", "available": True, "state": "Idle", "features": "Volume"}
SEARCH = {
    "query": "queen",
    "items": [
        {"uri": "local:track:1", "type": "Track", "name": "Bohemian Rhapsody", "subtitle": "Queen", "imageUrl": "/api/artwork/local/abc_D-1",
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
async def entry(hass: HomeAssistant, aioclient_mock):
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
    search.assert_awaited_once_with("queen", None)
    assert result["query"] == "queen"
    # Artwork of local music is given as an address on Home Assistant.
    assert result["items"][0]["imageUrl"] == f"/api/augora/{entry.entry_id}/artwork/abc_D-1"
    assert result["items"][0]["duration"] == "00:05:55"
    assert result["items"][1]["imageUrl"] == "https://i.scdn.co/x"


async def test_browse_without_uri_asks_for_the_sources(hass, entry):
    with patch("custom_components.augora.api.AugoraClient.browse", AsyncMock(return_value=BROWSE)) as browse:
        result = await hass.services.async_call("augora", "browse", {}, blocking=True, return_response=True)
        await hass.services.async_call("augora", "browse", {"uri": "tunein:folder:favorites"}, blocking=True, return_response=True)
    assert browse.await_args_list[0].args == (None, None)
    assert browse.await_args_list[1].args == ("tunein:folder:favorites", None)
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


async def test_search_as_another_user_sends_the_header(hass, entry, aioclient_mock):
    aioclient_mock.get("http://augora:4727/api/search?q=queen", json=SEARCH)
    await hass.services.async_call("augora", "search", {"query": "queen", "as_user": "Tobi Nauta"}, blocking=True, return_response=True)
    headers = aioclient_mock.mock_calls[-1][3]
    assert headers[ON_BEHALF_HEADER] == "Tobi%20Nauta"
    assert headers["Authorization"] == "Bearer act_x"


async def test_play_as_another_user(hass, entry):
    entity_id = next(iter(hass.states.async_entity_ids("media_player")))
    with patch("custom_components.augora.api.AugoraClient.play", AsyncMock(return_value={})) as play:
        await hass.services.async_call(
            "augora", "play", {"entity_id": entity_id, "media_id": "spotify:album:9", "enqueue": "add", "as_user": "tobi"}, blocking=True
        )
    play.assert_awaited_once_with("p1", "spotify:album:9", "Add", None, "tobi")


async def test_an_unknown_user_is_the_callers_mistake_and_asks_for_no_new_token(hass, entry):
    unknown = AugoraError("There is no user with that name.", code="on_behalf_unknown_user", status=403)
    with patch("custom_components.augora.api.AugoraClient.search", AsyncMock(side_effect=unknown)):
        with pytest.raises(ServiceValidationError) as raised:
            await hass.services.async_call("augora", "search", {"query": "q", "as_user": "nobody"}, blocking=True, return_response=True)
    assert "There is no Augora user named nobody" in str(raised.value)
    await hass.async_block_till_done()
    assert not any(f["context"].get("source") == "reauth" for f in hass.config_entries.flow.async_progress())


async def test_a_token_that_may_not_act_for_others_says_so(hass, entry):
    refused = AugoraError("This token may not act on behalf of others.", code="on_behalf_not_allowed", status=403)
    entity_id = next(iter(hass.states.async_entity_ids("media_player")))
    with patch("custom_components.augora.api.AugoraClient.play", AsyncMock(side_effect=refused)):
        with pytest.raises(ServiceValidationError, match="may not act on behalf of others"):
            await hass.services.async_call("augora", "play", {"entity_id": entity_id, "media_id": "spotify:track:1", "as_user": "tobi"}, blocking=True)


async def test_artwork_through_home_assistant(hass, entry, hass_client, aioclient_mock):
    aioclient_mock.get("http://augora:4727/api/artwork/local/abc_D-1", content=b"jpeg-bytes", headers={"Content-Type": "image/jpeg"})
    client = await hass_client()

    response = await client.get(f"/api/augora/{entry.entry_id}/artwork/abc_D-1")
    assert response.status == 200
    assert response.headers["Content-Type"] == "image/jpeg"
    assert await response.read() == b"jpeg-bytes"

    # Only artwork of a loaded Augora server, and only a plain token.
    assert (await client.get("/api/augora/other/artwork/abc_D-1")).status == 404
    assert (await client.get(f"/api/augora/{entry.entry_id}/artwork/a%2F..%2Fsecret")).status in (400, 404)


async def test_artwork_needs_a_login(hass, entry, hass_client_no_auth):
    client = await hass_client_no_auth()
    assert (await client.get(f"/api/augora/{entry.entry_id}/artwork/abc_D-1")).status == 401


async def test_unload(hass, entry):
    assert entry.state is ConfigEntryState.LOADED
