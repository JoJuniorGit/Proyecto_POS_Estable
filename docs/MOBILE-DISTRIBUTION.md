# Distribución móvil — CommandCenter POS (Android)

Handoff 07 (4.3). APK/AAB **interno** firmado para la app React Native + Expo
(`Mobile.Client/`, handoff 06). Sin publicación en tiendas públicas y sin modificar la app
en este handoff.

---

## 1. Requisitos

| Herramienta | Uso |
|---|---|
| Node.js 24+ y npm | Dependencias y bundle de la app |
| Expo SDK 58 (`Mobile.Client/package.json`) | Runtime de la app |
| Cuenta Expo/EAS | Build en la nube (recomendado) |
| Android SDK + JDK 17 | Solo para `expo prebuild` + Gradle local |
| `adb` | Instalación/verificación en dispositivo |

La app se vincula al hub por código (handoff 05). En LAN se permite HTTP para desarrollo;
**fuera de loopback el hub exige HTTPS** y certificado confiable.

---

## 2. Credenciales y keystore (fuera del repo)

Reglas no negociables:

- El **keystore**, sus contraseñas y `credentials.json` de EAS **nunca** se commitean.
  `Mobile.Client/.gitignore` ya excluye artefactos de build; agregar allí cualquier
  archivo local de firma antes de generarlo.
- Con **EAS Build**, EAS administra el keystore en la nube y `eas credentials` permite
  rotarlo/descargarlo; no hay keystore en el repositorio.
- Con **Gradle local**, generar el keystore en una ruta fuera del repo y referenciarlo por
  variables de entorno o `~/.gradle/gradle.properties` (nunca en `android/` versionado):

  ```powershell
  keytool -genkeypair -v -keystore "$env:USERPROFILE\keys\pos-mobile.keystore" `
    -alias pos-mobile -keyalg RSA -keysize 2048 -validity 10000
  ```

  ```properties
  # %USERPROFILE%\.gradle\gradle.properties  (NO versionado)
  POS_UPLOAD_STORE_FILE=C:/Users/<usuario>/keys/pos-mobile.keystore
  POS_UPLOAD_STORE_PASSWORD=<secreto>
  POS_UPLOAD_KEY_ALIAS=pos-mobile
  POS_UPLOAD_KEY_PASSWORD=<secreto>
  ```

  `android/app/build.gradle` debe leer esas variables; si no existen, el build de release
  falla en vez de firmar con una clave de debug.

---

## 3. Build con EAS (recomendado)

```bash
cd Mobile.Client
npm ci
npm test                 # 32 tests: dinero, payloads, store SQLite, sync, auth offline
npm run typecheck
npx eas-cli@latest login
npx eas-cli@latest build:configure   # genera eas.json (perfiles seguros, sin secretos)
```

Perfil interno sugerido (`eas.json`; no se versiona en este handoff porque no se toca la app):

```json
{
  "cli": { "version": ">= 16.0.0" },
  "build": {
    "preview": {
      "distribution": "internal",
      "android": { "buildType": "apk" }
    },
    "production": {
      "android": { "buildType": "app-bundle" }
    }
  }
}
```

```bash
npx eas-cli@latest build --platform android --profile preview    # APK interno
npx eas-cli@latest build --platform android --profile production # AAB (si se requiere)
```

EAS entrega un enlace de descarga del APK firmado; el APK se distribuye por el canal
interno del negocio (archivo directo, USB o almacenamiento interno), nunca por tiendas.

---

## 4. Build local con `expo prebuild` + Gradle

```bash
cd Mobile.Client
npx expo prebuild --platform android --clean
cd android
./gradlew assembleRelease        # APK: app/build/outputs/apk/release/app-release.apk
./gradlew bundleRelease          # AAB: app/build/outputs/bundle/release/app-release.aab
```

Sin keystore de release, Gradle firma con debug: **no distribuir ese APK**. Verificar la
firma:

```powershell
apksigner verify --print-certs app\build\outputs\apk\release\app-release.apk
```

---

## 5. Versión y compatibilidad con el hub

- `app.json` define `version` (versionName) y `android.versionCode`. **Subir `versionCode`
  en cada release** (EAS puede automatizarlo); `versionName` sigue SemVer (`1.0.0`).
- La app envía `X-Client-Version` en cada request. El hub responde **HTTP 426
  `ClientVersionObsolete`** si la versión es menor que
  `SystemSettings.MinimumClientVersion` (`Backend.API/appsettings.json`).
- `MinimumClientVersion` es **único** para desktop y móvil: subirlo solo cuando ambos
  clientes ya tengan una versión compatible desplegada; de lo contrario las cajas viejas
  quedan bloqueadas.
- Mobile v1 no tiene auto-update: una versión nueva se distribuye reinstalando el APK
  (misma `applicationId`, mayor `versionCode`). El pairing y los datos locales se
  conservan.

---

## 6. Instalación y actualización en el dispositivo

1. Habilitar "Instalar apps desconocidas" para el explorador/USB en el teléfono.
2. Copiar el APK y abrirlo, o instalar por ADB:
   ```bash
   adb install -r app-release.apk
   ```
3. **Actualizar:** instalar el nuevo APK con el mismo `applicationId`
   (`com.commandcenter.pos.mobile`) y `versionCode` mayor; Android reemplaza la app sin
   borrar datos. Un `applicationId` distinto crea una app nueva (no hacerlo).
4. Revocar un dispositivo perdido desde el hub (`GET /api/sync/devices`,
   `POST /api/sync/devices/{id}/revoke`); la app bloquea y pide re-vincular.

**Permisos usados:** INTERNET (hub), CAMERA (`expo-camera`, códigos de barras/QR) y
almacenamiento seguro de credenciales (`expo-secure-store`); no se solicita acceso amplio
a archivos. `usesCleartextTraffic` queda solo para LAN de desarrollo; producción debe usar
HTTPS.

---

## 7. Verificación y smoke

En hardware real (pendiente de dispositivo en la sesión de instalación):

- [ ] Firma del APK verificada (`apksigner`), `versionCode` correcto.
- [ ] Instalación limpia y actualización sobre la versión anterior.
- [ ] Login online + PIN offline.
- [ ] Snapshot de catálogo completo y venta local.
- [ ] Sync push/pull contra el hub sin duplicados.
- [ ] Hub sin internet: la app sigue operando offline.
- [ ] Revocación del dispositivo: 403 y re-vínculo.

Registrar versiones de Android/Expo y el resultado en el ANEXO de la sesión. La prueba en
dispositivo real y la VM limpia del hub son requisitos de aceptación del handoff 07 y
quedan pendientes cuando no hay hardware/entorno disponible.

---

## 8. Troubleshooting

| Síntoma | Acción |
|---|---|
| `eas build` pide login | `npx eas-cli@latest login`; el keystore administrado por EAS no se versiona |
| Gradle firma con debug | Definir `POS_UPLOAD_*` y configurar `signingConfigs.release`; no distribuir |
| App no conecta al hub | Verificar URL/HTTPS, firewall 5001 y certificado confiable (CA o instalar `.cer`) |
| HTTP 426 en la app | Actualizar el APK; el hub exige `MinimumClientVersion` mayor |
| Pairing remoto 503 | El hub no tiene TLS/reverse proxy; ver `REVERSE_PROXY.md` |
| Dispositivo revocado | Generar un código nuevo en el hub y re-vincular desde la app |

Ver también `INSTALLATION.md` §6 y `REVERSE_PROXY.md`.
