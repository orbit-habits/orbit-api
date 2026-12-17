# Suggest setup probe

This probe times `POST /api/habits/suggest-setup` on the staging API, with the real model. It sends the 50 titles of `titles.json`, 25 in `en` and 25 in `pt-BR`.

## Run

1. Sign in on staging with a Pro test account.
2. Run `ORBIT_TOKEN=<session token> node bench/SuggestSetupProbe/measure.mjs`.

A run takes about 5 minutes, because the route allows 15 requests in one minute. It uses 50 messages of the test account.

## Read the result

The last line holds `p50` and `p95` in milliseconds, and `correct`, the number of titles with an expected frequency. `repeated` is the time of a title that the cache answers. The probe stops when an answer misses a field that an old app reads.

The API keeps each answer for 1 hour for each account. Before you run the probe again, deploy the API again or wait 1 hour. A very low `fastest` value shows a cached title, so discard that run.
