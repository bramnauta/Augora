"""Constants for the Augora integration."""

DOMAIN = "augora"

CONF_URL = "url"
CONF_TOKEN = "token"

HUB_PATH = "/hubs/events"
SIGNAL_PLAYER_UPDATED = "augora_player_updated_{}"
SIGNAL_QUEUE_UPDATED = "augora_queue_updated_{}"
SIGNAL_NEW_PLAYER = "augora_new_player_{}"

# Fired on the Home Assistant bus when a podcast the token's user subscribed to publishes an episode.
EVENT_NEW_PODCAST_EPISODE = "augora_new_podcast_episode"

SERVICE_ANNOUNCE = "announce"
SERVICE_TRANSFER = "transfer"
SERVICE_SEARCH = "search"
SERVICE_BROWSE = "browse"
ATTR_CONFIG_ENTRY_ID = "config_entry_id"
ATTR_QUERY = "query"
ATTR_URI = "uri"
ATTR_TARGET_PLAYER = "target_player"
ATTR_MEDIA_ID = "media_id"
ATTR_VOLUME_LEVEL = "volume_level"
ATTR_RESUME = "resume"
ATTR_AUTOPLAY = "autoplay"

ERROR_NO_FREE_SPOTIFY_ACCOUNT = "spotify_no_free_account"
