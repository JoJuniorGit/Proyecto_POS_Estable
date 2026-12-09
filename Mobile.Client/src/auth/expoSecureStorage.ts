import * as SecureStore from 'expo-secure-store';
import type { SecureStorage } from './session';

/** Device keychain/keystore adapter. Tokens and PIN hashes never live in plain files. */
export const expoSecureStorage: SecureStorage = {
  getItem: (key) => SecureStore.getItemAsync(key),
  setItem: (key, value) => SecureStore.setItemAsync(key, value),
  deleteItem: (key) => SecureStore.deleteItemAsync(key),
};
