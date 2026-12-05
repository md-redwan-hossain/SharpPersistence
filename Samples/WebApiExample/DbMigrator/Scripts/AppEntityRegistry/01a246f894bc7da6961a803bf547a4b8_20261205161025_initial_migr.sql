BEGIN;

CREATE TABLE IF NOT EXISTS "categories" (
    "created_at" timestamp with time zone NOT NULL,
    "description" character varying(500) NULL,
    "id" bigint NOT NULL GENERATED ALWAYS AS IDENTITY,
    "name" character varying(120) NOT NULL,
    CONSTRAINT "pk_categories" PRIMARY KEY ("id")
);

COMMENT ON TABLE "categories" IS 'Product catalog categories';

COMMENT ON COLUMN "categories"."name" IS 'Unique category display name';

CREATE UNIQUE INDEX IF NOT EXISTS "ux_categories_name" ON "categories" ("name");

CREATE TABLE IF NOT EXISTS "products" (
    "category_id" bigint NOT NULL,
    "created_at" timestamp with time zone NOT NULL,
    "id" bigint NOT NULL GENERATED ALWAYS AS IDENTITY,
    "is_active" boolean NOT NULL,
    "name" character varying(200) NOT NULL,
    "price" numeric(18,2) NOT NULL,
    "sku" character varying(64) NOT NULL,
    "stock_quantity" integer NOT NULL,
    CONSTRAINT "pk_products" PRIMARY KEY ("id")
);

COMMENT ON TABLE "products" IS 'Catalog products linked to categories';

COMMENT ON COLUMN "products"."sku" IS 'Unique stock keeping unit';

CREATE INDEX IF NOT EXISTS "ix_products_category_id" ON "products" ("category_id");

CREATE UNIQUE INDEX IF NOT EXISTS "ux_products_sku" ON "products" ("sku");

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_catalog.pg_constraint c
        JOIN pg_catalog.pg_class t ON t.oid = c.conrelid
        JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace
        WHERE n.nspname = current_schema() AND t.relname = 'products' AND c.conname = 'fk_products_categories_category_id'
    ) THEN
        ALTER TABLE "products" ADD CONSTRAINT "fk_products_categories_category_id" FOREIGN KEY ("category_id") REFERENCES "categories" ("id") ON DELETE RESTRICT;
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_catalog.pg_constraint c
        JOIN pg_catalog.pg_class t ON t.oid = c.conrelid
        JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace
        WHERE n.nspname = current_schema() AND t.relname = 'products' AND c.conname = 'ck_products_price_non_negative'
    ) THEN
        ALTER TABLE "products" ADD CONSTRAINT "ck_products_price_non_negative" CHECK ("price" >= 0);
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_catalog.pg_constraint c
        JOIN pg_catalog.pg_class t ON t.oid = c.conrelid
        JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace
        WHERE n.nspname = current_schema() AND t.relname = 'products' AND c.conname = 'ck_products_stock_non_negative'
    ) THEN
        ALTER TABLE "products" ADD CONSTRAINT "ck_products_stock_non_negative" CHECK ("stock_quantity" >= 0);
    END IF;
END $$;

COMMIT;