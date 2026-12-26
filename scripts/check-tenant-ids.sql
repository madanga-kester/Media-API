DO $$
DECLARE
    r record;
    n bigint;
    total bigint := 0;
BEGIN
    FOR r IN SELECT table_name, column_name FROM information_schema.columns WHERE table_schema = 'public' AND column_name = 'TenantId' ORDER BY table_name LOOP
        EXECUTE format('SELECT count(*) FROM %I WHERE %I IS NOT NULL AND %I !~ %L', r.table_name, r.column_name, r.column_name, '^(biz|usr)_[0-9a-f]{32}$') INTO n;
        IF n > 0 THEN
            RAISE NOTICE '% rows in %.% do not match', n, r.table_name, r.column_name;
            total := total + n;
        END IF;
    END LOOP;
    FOR r IN SELECT table_name, column_name FROM information_schema.columns WHERE table_schema = 'public' AND column_name = 'OwnerId' ORDER BY table_name LOOP
        EXECUTE format('SELECT count(*) FROM %I WHERE %I IS NOT NULL AND %I !~ %L', r.table_name, r.column_name, r.column_name, '^(usr_[0-9a-f]{32}|service)$') INTO n;
        IF n > 0 THEN
            RAISE NOTICE '% rows in %.% do not match', n, r.table_name, r.column_name;
            total := total + n;
        END IF;
    END LOOP;
    RAISE NOTICE 'non-matching rows: %', total;
END $$;