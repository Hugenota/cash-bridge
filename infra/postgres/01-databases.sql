-- Runs once, on an empty data volume (postgres image init hook).
-- Each application gets its own login role and its own database, and cannot
-- connect to the others: the simulators must integrate through the API only.
\getenv app_password APP_DB_PASSWORD

CREATE ROLE cashbridge LOGIN PASSWORD :'app_password';
CREATE ROLE provider_simulator LOGIN PASSWORD :'app_password';
CREATE ROLE device_simulator LOGIN PASSWORD :'app_password';

CREATE DATABASE cashbridge OWNER cashbridge;
REVOKE CONNECT ON DATABASE cashbridge FROM PUBLIC;

CREATE DATABASE provider_simulator OWNER provider_simulator;
REVOKE CONNECT ON DATABASE provider_simulator FROM PUBLIC;

-- Keep this database last: the compose health check uses it as proof that the script finished.
CREATE DATABASE device_simulator OWNER device_simulator;
REVOKE CONNECT ON DATABASE device_simulator FROM PUBLIC;
