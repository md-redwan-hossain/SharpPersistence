BEGIN;

ALTER TABLE IF EXISTS "products" DROP CONSTRAINT IF EXISTS "fk_products_categories_category_id";

DROP TABLE IF EXISTS "categories" CASCADE;

DROP TABLE IF EXISTS "products" CASCADE;

COMMIT;