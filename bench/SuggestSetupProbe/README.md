# Suggest setup probe

This probe times `POST /api/habits/suggest-setup` on the staging API, with the real model. It sends the 50 titles of `titles.json`, 25 in `en` and 25 in `pt-BR`.

## Run

1. Sign in on staging with a Pro test account.
2. Run `ORBIT_TOKEN=<session token> node bench/SuggestSetupProbe/measure.mjs`.
3. To time the schedule stage alone, add `--stage schedule`. To time the two stages of one creation, add `--stage split`. The allowed values are `full` (the default), `schedule` and `split`. Any other value stops the run before the first request.

The `schedule` stage sends `stage: "schedule"` in each request. Its time is the time to the frequency. The answer has `isComplete` false, or true when the cache holds the whole setup. The probe stops on any other value and names the title.

The `split` stage sends `stage: "schedule"` for each title and times it. When the answer has `isComplete` false, the probe sends `stage: "details"` for the same title and times it. The probe stops when the details answer has `isComplete` other than true. A title with a complete schedule answer gets no details request.

A `full` or `schedule` run takes about 5 minutes, because the probe waits 4.5 seconds between titles. A `split` run takes about 7 minutes, because it waits 5 seconds between titles and makes two requests for each title. That keeps the pace at 24 requests a minute or fewer, under the limit of 30. A run uses 50 messages of the test account, because the details request of a creation costs nothing.

## Read the result

The last line holds `stage`, `titles`, `p50` and `p95` in milliseconds, and `correct`, the number of titles with an expected frequency. In the `split` stage, `p50`, `p95`, `fastest`, `repeated` and `correct` describe the schedule stage, and `detailsP50` is the median time of the details stage. `repeated` is the time of a title that the cache answers. The probe stops when an answer misses a field that an old app reads.

The API keeps each answer for 1 hour for each account. A second run, with the same stage or another, finds the answers in the cache. Before you run the probe again, deploy the API again or wait 1 hour. A very low `fastest` value shows a cached title, so discard that run.
