DO $$
BEGIN
    IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'cloudswitch_api_login') THEN
        CREATE ROLE cloudswitch_api_login LOGIN PASSWORD 'cloudswitch-api-dev';
    ELSE
        ALTER ROLE cloudswitch_api_login LOGIN PASSWORD 'cloudswitch-api-dev';
    END IF;
    IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'cloudswitch_worker_login') THEN
        CREATE ROLE cloudswitch_worker_login LOGIN PASSWORD 'cloudswitch-worker-dev';
    ELSE
        ALTER ROLE cloudswitch_worker_login LOGIN PASSWORD 'cloudswitch-worker-dev';
    END IF;
    IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'cloudswitch_notifications_login') THEN
        CREATE ROLE cloudswitch_notifications_login LOGIN PASSWORD 'cloudswitch-notifications-dev';
    ELSE
        ALTER ROLE cloudswitch_notifications_login LOGIN PASSWORD 'cloudswitch-notifications-dev';
    END IF;
    IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'cloudswitch_terraform_login') THEN
        CREATE ROLE cloudswitch_terraform_login LOGIN PASSWORD 'cloudswitch-terraform-dev';
    ELSE
        ALTER ROLE cloudswitch_terraform_login LOGIN PASSWORD 'cloudswitch-terraform-dev';
    END IF;
END $$;

GRANT cloudswitch_api TO cloudswitch_api_login;
GRANT cloudswitch_worker TO cloudswitch_worker_login;
GRANT cloudswitch_notifications TO cloudswitch_notifications_login;
GRANT cloudswitch_terraform TO cloudswitch_terraform_login;
