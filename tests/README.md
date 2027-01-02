# Tests

## Which context a test uses

- A test of the shape of a query builds its context with `SqliteOrbitDbContextFactory`.
- A test that needs the behavior of Postgres uses `Orbit.Infrastructure.Tests/Persistence/PostgresTestDatabase.cs`.
- `Orbit.Infrastructure.Tests/Persistence/QueryRoundTripCountTests.cs` shows how to prove that the number of queries does not grow with the rows.

## Test accounts

These accounts skip the email code of Amazon SES. `SendCodeCommand` uses the fixed code of the pair.

- `TEST_ACCOUNTS` holds `email:code` pairs with commas between them, for staging and local runs. `email:code:pro` gives the account lifetime Pro at sign-in. Production does not start when it is set.
- `REVIEW_ACCOUNT_EMAIL` and `REVIEW_ACCOUNT_CODE` name the one store review account of production. Other environments ignore the pair.
