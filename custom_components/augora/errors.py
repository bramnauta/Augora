"""Turns an error of Augora into the error Home Assistant shows."""

from __future__ import annotations

from typing import Any, NoReturn

from homeassistant.exceptions import HomeAssistantError, ServiceValidationError

from .api import AugoraAuthError, AugoraError
from .const import DOMAIN, ERROR_NO_FREE_SPOTIFY_ACCOUNT, ERROR_ON_BEHALF_NOT_ALLOWED, ERROR_ON_BEHALF_UNKNOWN_USER


def raise_error(hub: Any, err: AugoraError, as_user: str | None = None) -> NoReturn:
    """A rejected token asks for a new one; acting for someone who does not exist, or may not, is the caller's mistake."""
    if isinstance(err, AugoraAuthError):
        hub.entry.async_start_reauth(hub.hass)
        raise HomeAssistantError(str(err)) from err
    if err.code == ERROR_NO_FREE_SPOTIFY_ACCOUNT:
        holders = ", ".join(f"{h.get('accountName')} → {h.get('playerName')}" for h in err.details.get("holders", []))
        # Callers (Huize Nauta) recognise this text: it is in English whatever the language.
        raise HomeAssistantError(f"All Spotify accounts are in use ({holders})") from err
    if err.code == ERROR_ON_BEHALF_UNKNOWN_USER:
        raise ServiceValidationError(
            f"There is no Augora user named {as_user}",
            translation_domain=DOMAIN,
            translation_key=ERROR_ON_BEHALF_UNKNOWN_USER,
            translation_placeholders={"user": as_user or ""},
        ) from err
    if err.code == ERROR_ON_BEHALF_NOT_ALLOWED:
        raise ServiceValidationError(
            "The Augora token of this integration may not act on behalf of others",
            translation_domain=DOMAIN,
            translation_key=ERROR_ON_BEHALF_NOT_ALLOWED,
        ) from err
    raise HomeAssistantError(str(err)) from err
