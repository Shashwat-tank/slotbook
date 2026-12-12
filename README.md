# SlotBook

**Appointment booking API in C# / ASP.NET Core 10 that can't double-book, even under concurrent load.**

Clients book services with staff, get confirmation and reminder emails, and join a waitlist when a day is full. When someone cancels, the slot is offered to whoever has waited longest and held for them for 30 minutes. Staff manage their own calendar and time off. Admins see utilization, no-show rate and revenue.

The demo is a fictional physio and massage clinic in Calgary, with a small web front end on top of the API.

**Live demo:** [slotbook-74wz.onrender.com](https://slotbook-74wz.onrender.com) (free hosting, so the first load can take ~30 s) · **API docs:** `/docs` (Scalar, OpenAPI 3.1)

| Book | Admin dashboard |
| --- | --- |
| ![Booking page](docs/booking.png) | ![Dashboard](docs/dashboard.png) |

Demo accounts (password `demo1234`): `client@slotbook.dev`, `maya@slotbook.dev` (staff), `admin@slotbook.dev`.

## What it shows

| Area | How |
| --- | --- |
| **No double-booking** | A Postgres `EXCLUDE USING gist` constraint over `(staff_id, tstzrange(starts_at, blocked_until))` for confirmed bookings. The app checks availability first for a friendly error, but the database is the source of truth. A test fires 10 simultaneous requests at one slot: exactly 1 succeeds, 9 get `409 Conflict`. |
| **Availability engine** | Pure, dependency-free C# (`SlotBook.Core`). It works out open slots from weekly hours, time off, existing bookings, buffer time after each service, minimum notice and booking horizon. It handles daylight-saving jumps and is unit tested on its own. |
| **Background jobs** | Three `BackgroundService` workers: email dispatcher, reminder scheduler and waitlist matcher. They poll on a timer and can also be woken right away through a `Channel` signal. |
| **Transactional outbox** | Emails are written to a `notifications` table in the same transaction as the booking change, so a crash can't lose or invent an email. The dispatcher claims rows with `FOR UPDATE SKIP LOCKED`, which is safe across several instances, and retries with exponential backoff (5 attempts). |
| **Waitlist with holds** | A cancelled slot is offered first-come-first-served. While the offer is open, the slot is hidden from everyone else. Offers that aren't claimed expire and pass to the next person. A Postgres advisory lock keeps waitlist passes to one instance at a time. |
| **Auth** | JWT bearer tokens, three roles (client, staff, admin) enforced with policies. Clients can't see or change other people's bookings (`404`, not `403`, so nothing leaks). Cancelling and rescheduling close 12 hours before the start. |
| **Concurrency** | Postgres `xmin` row versions give optimistic concurrency on bookings and waitlist entries. |
| **API quality** | Minimal APIs grouped by feature, RFC 9457 problem details, DataAnnotations validation, per-IP rate limiting, `/health`, OpenAPI with Bearer auth. |
| **Testing** | 44 tests. Integration tests run the real app (`WebApplicationFactory`) against a real, throwaway Postgres database, with a controllable clock so expiry, reminders and backoff are tested without waiting. |
| **Ops** | Docker multi-stage image, docker compose, GitHub Actions CI (build with warnings as errors, tests with a Postgres service, Docker build), a Render blueprint, and `DATABASE_URL` support for Neon or Render. |

## Architecture

```
src/
  SlotBook.Core/        Pure scheduling logic: TimeRange, SlotFinder, booking rules (no I/O)
  SlotBook.Api/
    Bookings/           ScheduleService (DB -> SlotFinder), BookingService (create/cancel/move)
    Waitlist/           Join, accept, and the matching pass the worker runs
    Notifications/      Outbox, email senders (log or SMTP), dispatcher and reminder jobs
    Endpoints/          Minimal API route groups + DTOs
    Data/               EF Core model, migrations (incl. the exclusion constraint), demo seeder
    Infrastructure/     Problem details, validation filter, worker loop, Postgres helpers
    wwwroot/            Plain JS front end (no build step)
tests/
  SlotBook.Core.Tests/  Slot finding, buffers, time off, DST, cutoffs
  SlotBook.Api.Tests/   HTTP + real Postgres: races, roles, waitlist, outbox retries, stats
```

How a booking request flows:

1. `POST /api/bookings` → `BookingService` loads the staff schedule for that local day and asks `SlotFinder` whether the exact start time is a real open slot.
2. If no staff member was picked, it tries whoever is least busy that day first.
3. It inserts the booking and the confirmation email (outbox row) in one `SaveChanges`.
4. If another request won the race, Postgres raises an exclusion violation (`23P01`). The service tries the next free staff member, or returns `409`.
5. After the commit, an EF Core interceptor wakes the email dispatcher.

## Run it locally

With Docker:

```bash
docker compose up --build
# open http://localhost:8080 (demo data is seeded on first start)
```

With the .NET 10 SDK and a local Postgres:

```bash
export ConnectionStrings__Default="Host=localhost;Database=slotbook;Username=postgres;Password=postgres"
dotnet run --project src/SlotBook.Api --environment Development
# http://localhost:5000, API docs at /docs
```

Run the tests (they create and drop their own database):

```bash
export TEST_DATABASE_URL="Host=localhost;Username=postgres;Password=postgres;Database=postgres"
dotnet test
```

## Configuration

| Setting | Default | Notes |
| --- | --- | --- |
| `DATABASE_URL` or `ConnectionStrings__Default` | local Postgres | `postgres://user:pass@host/db?sslmode=require` URLs are accepted |
| `Jwt__Key` | none (required) | 32+ characters |
| `Booking__TimeZone` | `America/Edmonton` | Working hours and "days" use this zone |
| `Booking__SlotStepMinutes` | 15 | |
| `Booking__MinNoticeMinutes` | 60 | |
| `Booking__CancellationCutoffHours` | 12 | Clients only, staff and admins can always change bookings |
| `Booking__WaitlistOfferMinutes` | 30 | |
| `Smtp__Host`, `Smtp__User`, `Smtp__Password`, `Smtp__From` | unset | Unset means emails go to the log (and stay in the outbox table) |
| `Seed__Demo` | false | Seeds the demo clinic into an empty database |

## Deploy (free)

1. Create a free Postgres database on [Neon](https://neon.tech) and copy its connection string.
2. On [Render](https://render.com), choose **New → Blueprint** and point it at this repo. `render.yaml` sets up a free Docker web service.
3. Paste the Neon string into `DATABASE_URL`. Migrations and demo data run on startup.

The free Render plan sleeps when idle, so the first request after a while takes about 30 seconds.
