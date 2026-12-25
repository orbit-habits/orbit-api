---
key: google-calendar
display_name: Google Calendar
related_capabilities: [calendar.read, calendar.sync.manage]
related_surfaces: [calendar-sync]
version: 1
derived_from:
  - src/Orbit.Api/Controllers/CalendarController.cs GetEvents
  - src/Orbit.Api/Controllers/CalendarController.cs SetAutoSync
  - src/Orbit.Application/Common/PayGateService.cs CanAccessCalendar
---

# Google Calendar

Orbit shows the events of your Google Calendar beside the habits of the day, and can import events as habits. It is part of Orbit Pro.

## How to connect it

1. Open Profile and choose **Calendar sync**. On the Free plan, this page shows the way to Pro.
2. Choose **Connect Google** and sign in with your Google account. Orbit gets read access to your events, and changes nothing in Google.
3. Choose the calendars that Orbit reads.
4. Turn on **Automatic sync** to see new events by themselves, or select the events to import as habits.

Orbit cannot connect the account for you: the Google sign-in is yours. When the connection ends, the same page shows **Reconnect**.
