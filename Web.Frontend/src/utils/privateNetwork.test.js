import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert';
import { isPrivateOrLoopbackHost } from './privateNetwork.js';

describe('privateNetwork.js host policy', () => {
  let originalWindow;

  beforeEach(() => {
    originalWindow = global.window;
    global.window = undefined;
  });

  afterEach(() => {
    global.window = originalWindow;
  });

  it('accepts loopback hostnames', () => {
    for (const host of ['localhost', 'LOCALHOST', '127.0.0.1', '127.0.0.2', '::1', '[::1]']) {
      assert.strictEqual(isPrivateOrLoopbackHost(host), true, host);
    }
  });

  it('normalizes IPv4-mapped IPv6 addresses in dotted and hex forms', () => {
    for (const host of [
      '::ffff:192.168.1.25',
      '[::ffff:192.168.1.25]',
      '::ffff:10.0.0.1',
      '::ffff:169.254.10.20',
      '::ffff:c0a8:119',
      '[::ffff:c0a8:119]',
      '::ffff:7f00:2',
    ]) {
      assert.strictEqual(isPrivateOrLoopbackHost(host), true, host);
    }
  });

  it('accepts RFC 1918 private ranges', () => {
    for (const host of [
      '10.0.0.1',
      '10.255.255.254',
      '172.16.0.1',
      '172.31.255.254',
      '192.168.0.1',
      '192.168.255.254',
    ]) {
      assert.strictEqual(isPrivateOrLoopbackHost(host), true, host);
    }
  });

  it('accepts the IPv4 link-local range 169.254/16', () => {
    for (const host of ['169.254.0.1', '169.254.10.20', '169.254.255.254']) {
      assert.strictEqual(isPrivateOrLoopbackHost(host), true, host);
    }
  });

  it('rejects adjacent and public ranges', () => {
    for (const host of [
      '172.15.0.1',
      '172.32.0.1',
      '11.0.0.1',
      '192.169.0.1',
      '169.253.0.1',
      '169.255.0.1',
      '8.8.8.8',
      '203.0.113.10',
      '999.1.1.1',
      '[::ffff:8.8.8.8]',
      '[2001:db8::1]',
      'example.com',
      '',
      null,
    ]) {
      assert.strictEqual(isPrivateOrLoopbackHost(host), false, String(host));
    }
  });

  it('accepts the document same-origin hostname', () => {
    global.window = { location: { hostname: 'pos.local' } };

    assert.strictEqual(isPrivateOrLoopbackHost('pos.local'), true);
    assert.strictEqual(isPrivateOrLoopbackHost('POS.LOCAL'), true);
    assert.strictEqual(isPrivateOrLoopbackHost('other.local'), false);
  });
});
