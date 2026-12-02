# Changelog

## 0.3.6

- The Augora Cast receiver now has its own now-playing screen on TVs and Nest Hubs: large cover on a blurred background, title, artist and progress.

## 0.3.5

- Fixed the Augora Cast receiver crashing before it started, which left devices on a loading spinner.

## 0.3.4

- Fixed the Cast receiver page (`/receiver/`) returning an error.

## 0.3.3

- Fixed the web interface crashing on a list that contains the same item twice, such as a track twice in a Spotify playlist.

## 0.3.2

- Cast devices now play in Augora's own receiver, so TVs and Nest Hubs show "Augora" instead of the Default Media Receiver. The receiver is the page served at `/receiver/` on your Augora address. You can use another receiver with the new option `cast_receiver_app_id`.
- Fixed the player bar at the bottom overlapping the page, or disappearing behind the navigation bar, in the Home Assistant app on a phone.

## 0.3.1

- Updated to .NET 11 and Aspire 13.6.5.
- Cast: reconnects and retries once when the connection to a device is lost.

## 0.3.0

- Podcast subscriptions are now personal, per user.
- Augora remembers how far you listened and announces new episodes.

## 0.2.2

- Search results come as one list, ranked by relevance.

## 0.2.1

- Better ranking of search results, and unrelated results are no longer queued after the one you played.

## 0.2.0

- Autoplay adds tracks that fit the last one, using Last.fm (option `lastfm_api_key`).
