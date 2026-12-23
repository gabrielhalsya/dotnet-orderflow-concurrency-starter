-- Run only from a trusted database administration session.
-- First register a normal account through the application.
-- Then run: psql "$DATABASE_URL" -v email='operator@example.com' -f scripts/promote-user-to-admin.sql
-- Review the affected-row count. Exactly one existing Customer account should be updated.
UPDATE "Users"
SET "Role" = 'Admin'
WHERE lower("Email") = lower(:'email')
  AND "Role" = 'Customer';
