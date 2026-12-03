# Changelog

## 0.3.15

- API tokens can act on behalf of other users: an admin creates one with "May act on behalf of other users" (Account), and a request with the header `X-Augora-On-Behalf-Of` then works as that user (their Spotify account, podcasts and favourites).
- Home Assistant integration: `augora.search` and `augora.browse` take an optional `as_user`, and the new entity action `augora.play` starts something as a user (with `enqueue`, `autoplay` and `as_user`). A program with several users needs only the token in Home Assistant.
- The artwork of local music is served by Home Assistant (`/api/augora/<entry>/artwork/<token>`), and the actions give that address, so a client needs nothing but Home Assistant.

## 0.3.14

- Home Assistant integration: the actions `augora.search` and `augora.browse` return what Augora's search and browse give, as the user of the integration's token, so other programs can search without a token of their own.
- The media players support `media_player.search_media` (all sources, filtered by media class).
- When Augora rejects the integration's token while it runs, Home Assistant asks for a new one right away instead of at the next restart.

## 0.3.13

- Spotify (Soloist) tracks are now captured into memory one by one, faster than they play, and served as a file of the track's length. Cast devices, the Nest Hub included, show the time and progress of a Spotify track and seek and pause in it themselves.
- Gapless playback: while an item plays, the next one is prepared (a Spotify track is captured as soon as the current one is complete). Cast devices get it ahead in their own queue and go on to it without a pause; Augora's queue stays in charge.
- The Cast receiver's own progress bar is gone: the device's own bar shows the time now.
- Soloist's audio goes through a PulseAudio pipe sink instead of a null sink recorded by ffmpeg; the `SoloistPreroll` option is gone.

## 0.3.12

- Shuffle and repeat buttons on the web interface's player bar, next to previous and next.
- The Cast receiver now sends Augora's shuffle and repeat in its media status, so the Nest Hub's buttons can keep showing them after a new track. Repeat takes the mode the button asks for.
- Shuffle or repeat changed in Augora is sent to the Cast receiver too.
- Fixed a Cast device still showing as playing (pause and stop active) after its cast was stopped from the Google Home app.
- Augora logs which app a Cast device runs and its multizone (speaker group) updates, to look into speakers added from the Nest Hub.

## 0.3.11

- Fixed Cast devices (a Nest Hub in particular) dropping their connection to Augora whenever their receiver app stopped or started, which made the player unavailable and Next fail. Augora now only disconnects when the device stops answering.
- Fixed Next and Previous on the Nest Hub screen doing nothing: the Cast player reports them as a queue jump.

## 0.3.10

- Tapping the progress bar on the Cast receiver jumps to that point in the item (Spotify restarts the item there, as in the rest of Augora).

## 0.3.9

- Moving a stream in the Google Home app (Cast stream transfer) now works: Augora moves the whole queue to the other device instead of only the current track.
- Fixed the buttons on the Cast receiver doing nothing: Augora's Cast library dropped their messages. Playing also retries once when the connection to a device is lost while a track is loading.
- The Cast receiver shows the elapsed time and a progress bar for streams that play continuously (Spotify), where the device itself shows no length.
- Fixed a Cast device showing as unavailable after its cast was stopped from the Google Home app.
- The Cast receiver now uses the standard Cast controls for previous, next, shuffle and repeat, so they work on a Nest Hub by touch and on a TV with its remote. Only the move button is Augora's own.

## 0.3.8

- The Cast receiver buttons now show on every device, also on a TV, and can be used with the arrow keys and Enter of a remote. They no longer wait for the load event of the media.

## 0.3.7

- Fixed the buttons on the Cast receiver not showing on a Nest Hub: the receiver now asks the device whether it has a touch screen.

## 0.3.6

- Move a stream to another speaker or group, with the whole queue, from the web interface, the Android app, the TV app, Home Assistant (`augora.transfer`) and the Cast receiver screen. A target group that contains the old player works too.
- The Cast receiver now looks like the standard Cast player and has next, previous, shuffle, repeat and move buttons on touch screens such as the Nest Hub.
- Fixed the title and artist on the Cast receiver staying on the first track when playback continues to later tracks.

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
