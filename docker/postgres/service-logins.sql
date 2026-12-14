\getenv api_password API_PASSWORD
SELECT 'CREATE ROLE cloudswitch_api_login LOGIN'
WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'cloudswitch_api_login') \gexec
ALTER ROLE cloudswitch_api_login LOGIN PASSWORD :'api_password';
GRANT cloudswitch_api TO cloudswitch_api_login;

\getenv worker_password WORKER_PASSWORD
SELECT 'CREATE ROLE cloudswitch_worker_login LOGIN'
WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'cloudswitch_worker_login') \gexec
ALTER ROLE cloudswitch_worker_login LOGIN PASSWORD :'worker_password';
GRANT cloudswitch_worker TO cloudswitch_worker_login;

\getenv notifications_password NOTIFICATIONS_PASSWORD
SELECT 'CREATE ROLE cloudswitch_notifications_login LOGIN'
WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'cloudswitch_notifications_login') \gexec
ALTER ROLE cloudswitch_notifications_login LOGIN PASSWORD :'notifications_password';
GRANT cloudswitch_notifications TO cloudswitch_notifications_login;

\getenv terraform_password TERRAFORM_PASSWORD
SELECT 'CREATE ROLE cloudswitch_terraform_login LOGIN'
WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'cloudswitch_terraform_login') \gexec
ALTER ROLE cloudswitch_terraform_login LOGIN PASSWORD :'terraform_password';
GRANT cloudswitch_terraform TO cloudswitch_terraform_login;
