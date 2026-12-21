const fs = require('fs');
const path = require('path');
const { withAndroidManifest, withDangerousMod } = require('@expo/config-plugins');

const CERT_ENV = 'POS_HUB_CERT';
const DEFAULT_CERT = 'C:\\Program Files (x86)\\Sistema POS Administrador\\BackendAPI\\certs\\pos-https.cer';
const RAW_NAME = 'hub_cert';

function resolveCertificate() {
  const candidate = process.env[CERT_ENV] || DEFAULT_CERT;
  if (!fs.existsSync(candidate)) {
    throw new Error(
      `[withHubCertificate] No se encontró el certificado del hub en "${candidate}". ` +
      `Defina ${CERT_ENV} con la ruta al pos-https.cer de esta instalación.`,
    );
  }
  return candidate;
}

// El hub usa un certificado autofirmado por puesto. Sin anclarlo, Android rechaza
// el TLS del QR y el pairing falla como "no se pudo conectar".
module.exports = function withHubCertificate(config) {
  config = withAndroidManifest(config, (config) => {
    const application = config.modResults.manifest.application?.[0];
    if (!application) {
      throw new Error('[withHubCertificate] No se encontró <application> en AndroidManifest.xml.');
    }
    application.$['android:networkSecurityConfig'] = '@xml/network_security_config';
    return config;
  });

  config = withDangerousMod(config, ['android', (config) => {
    const resDir = path.join(config.modRequest.platformProjectRoot, 'app', 'src', 'main', 'res');
    const rawDir = path.join(resDir, 'raw');
    const xmlDir = path.join(resDir, 'xml');
    fs.mkdirSync(rawDir, { recursive: true });
    fs.mkdirSync(xmlDir, { recursive: true });
    fs.copyFileSync(resolveCertificate(), path.join(rawDir, `${RAW_NAME}.cer`));
    fs.writeFileSync(
      path.join(xmlDir, 'network_security_config.xml'),
      `<?xml version="1.0" encoding="utf-8"?>
<network-security-config>
    <base-config cleartextTrafficPermitted="true">
        <trust-anchors>
            <certificates src="system" />
            <certificates src="@raw/${RAW_NAME}" />
        </trust-anchors>
    </base-config>
</network-security-config>
`,
    );
    return config;
  }]);

  return config;
};
