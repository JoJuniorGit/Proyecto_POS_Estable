import { DatabaseSync } from 'node:sqlite';
import type { SqliteDriver, SqlValue } from './driver';

/** Test driver: the real SQLite engine from Node 24, so store tests execute the same SQL. */
export function openNodeSqliteDriver(path = ':memory:'): SqliteDriver & { close(): void } {
  const database = new DatabaseSync(path);
  return {
    exec: async (sql) => {
      database.exec(sql);
    },
    run: async (sql, params: SqlValue[] = []) => {
      database.prepare(sql).run(...params);
    },
    all: async <T>(sql: string, params: SqlValue[] = []) =>
      database.prepare(sql).all(...params) as T[],
    first: async <T>(sql: string, params: SqlValue[] = []) =>
      (database.prepare(sql).get(...params) as T | undefined) ?? null,
    close: () => database.close(),
  };
}
