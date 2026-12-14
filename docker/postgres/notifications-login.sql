\getenv notifications_password NOTIFICATIONS_PASSWORD
SELECT 'CREATE ROLE cloudswitch_notifications_login LOGIN'
WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'cloudswitch_notifications_login') \gexec
ALTER ROLE cloudswitch_notifications_login LOGIN PASSWORD :'notifications_password';
GRANT cloudswitch_notifications TO cloudswitch_notifications_login;
