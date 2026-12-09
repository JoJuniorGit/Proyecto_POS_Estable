import { openDatabaseAsync } from 'expo-sqlite';
import type { SqliteDriver, SqlValue } from './driver';

export async function openExpoSqliteDriver(databaseName = 'commandcenter.db'): Promise<SqliteDriver> {
  const database = await openDatabaseAsync(databaseName);
  await database.execAsync('PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;');

  return {
    exec: (sql) => database.execAsync(sql),
    run: async (sql, params: SqlValue[] = []) => {
      await database.runAsync(sql, params as never[]);
    },
    all: (sql, params: SqlValue[] = []) => database.getAllAsync(sql, params as never[]),
    first: (sql, params: SqlValue[] = []) => database.getFirstAsync(sql, params as never[]),
  };
}
