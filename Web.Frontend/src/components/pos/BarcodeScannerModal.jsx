import { useEffect, useRef, useState, useCallback, useMemo } from 'react';
import {
  BrowserMultiFormatReader,
  BarcodeFormat,
  DecodeHintType,
} from '@zxing/library';
import { 
  AlertCircle, 
  XCircle, 
  Plus, 
  Minus, 
  Barcode,
  X,
  Wand2,
} from 'lucide-react';
import Modal from '../ui/Modal';
import BarcodeScannerHud from './BarcodeScannerHud';
import BarcodeScannerControls from './BarcodeScannerControls';
import { getProductBySku } from '../../services/productsApi';
import { isValidBarcode } from '../../utils/barcodeValidator';
import { playScanSuccess, playScanWarning, playScanError, closeAudioContext } from '../../utils/soundEffects';
import { registerShutdownCleanup } from '../../utils/shutdownRegistry';
import { checkBarcodeDetectorSupport, createNativeBarcodeDetector } from '../../utils/nativeBarcodeScanner';
import {
  isLaptopOrDesktopEnvironment,
  processMultiPassLaptopFrame,
  captureLaptopFrameSignature,
  isFrameSignatureChanged,
  planLaptopVisionTick,
  LAPTOP_VISION_BASE_INTERVAL_MS,
} from '../../utils/laptopVisionEnhancer';
import { formatBsS, formatUSD, resolveBsSPrice, resolveEffectiveBsS } from '../../utils/formatters';
import { useExchangeRate } from '../../context/ExchangeRateContext';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { resolveCameraGuidance, shouldFallbackWithoutDeviceId } from '../../utils/scannerCameraErrors';
import './BarcodeScannerModal.css';

const INSECURE_CONTEXT_MESSAGE =
  'La cámara requiere una conexión segura (HTTPS o localhost). Esta página se abrió con http:// y una IP de red. ' +
  'Abra el sistema en esta PC con https://localhost:5001, o configure HTTPS para usarlo desde otros dispositivos.';

const MIN_GLOBAL_INTERVAL_MS = 150;
const SAME_CODE_COOLDOWN_MS = 2000;
const ATTEMPT_PACING_MS = 50;

/**
 * 14B/S2: extracción única del texto de un resultado ZXing. `getText` es una función (no una
 * propiedad string): llamarla con optional chaining y recortar el resultado evita el
 * `TypeError` de aplicar `.trim()` al método. Un resultado vacío devuelve ''.
 * @param {{ getText?: () => string } | null | undefined} zxingResult
 * @returns {string}
 */
export function extractDecodedText(zxingResult) {
  const text = zxingResult?.getText?.()?.trim();
  return text || '';
}

/**
 * 8.186-T2 (S1/S3): precio del preview de escaneo. Prioriza el Bs.S EFECTIVO proyectado por el
 * servidor (quick-check `effectivePriceBsS`, motor único + tasa vigente); el canónico USD × tasa
 * (8.143) queda solo como fallback documentado si el campo falta o viene <= 0.
 */
export function resolveScannedPreviewPrice(info, exchangeRate, profile = null) {
  const bs = resolveEffectiveBsS(
    info.effectivePriceBsS,
    resolveBsSPrice(info.priceUSD, info.priceBsS, exchangeRate)
  );
  // 8.211-T4b2b1 (S9): el perfil activo decide el símbolo; en Single ambos helpers colapsan a
  // la primaria. Sin perfil se conserva el contrato legacy Bs.S/$ de los llamadores antiguos.
  return bs > 0
    ? formatBsS(bs, 2, undefined, profile)
    : formatUSD(Number(info.priceUSD), 2, undefined, profile);
}

export default function BarcodeScannerModal({ 
  isOpen, 
  onClose, 
  onCodeScanned, 
  resolveProduct = getProductBySku,
  currentSale = null,
  onUpdateQuantity = null,
}) {
  const videoRef = useRef(null);
  const filterCanvasRef = useRef(null);
  const signatureCanvasRef = useRef(null);
  const onCodeScannedRef = useRef(onCodeScanned);
  const resolveProductRef = useRef(resolveProduct);
  const resultSeqRef = useRef(0);
  const lastCodeRef = useRef(null);
  const lastHitAtRef = useRef(0);
  const codeVisibleRef = useRef(false);
  const lastSuppressedWarnAtRef = useRef(0);
  const activeStreamRef = useRef(null);
  const zxingReaderRef = useRef(null);
  const nativeActiveRef = useRef(false);
  const laptopVisionActiveRef = useRef(false);
  const sessionCancelTokenRef = useRef(0);
  const boundingBoxRef = useRef(null);
  const boundingBoxTimerRef = useRef(null);
  const revocationListenerRef = useRef(null);

  // 8.143: la tasa vigente llega por contexto, pero los loops de cámara capturan el callback de
  // decode una sola vez; el ref garantiza que cada escaneo use la tasa más reciente.
  const { exchangeRate } = useExchangeRate();
  const exchangeRateRef = useRef(exchangeRate);
  useEffect(() => {
    exchangeRateRef.current = exchangeRate;
  }, [exchangeRate]);

  // Los loops de cámara capturan el callback una sola vez; el ref mantiene el perfil vigente
  // sin reiniciar la sesión de escaneo cuando el usuario cambia el régimen monetario.
  const { profile, formatPrimary, formatSecondary } = useMonetaryProfile();
  const monetaryProfileRef = useRef(profile);
  useEffect(() => {
    monetaryProfileRef.current = profile;
  }, [profile]);

  // Detección de entorno: Laptop/PC vs Mobile
  const isLaptop = useMemo(() => isLaptopOrDesktopEnvironment(), []);

  const [starting, setStarting] = useState(false);
  const [status, setStatus] = useState({ type: 'info', text: '' });
  const [result, setResult] = useState(null);
  const [cooldownKey, setCooldownKey] = useState(0);
  const [recentScannedProductIds, setRecentScannedProductIds] = useState([]);
  const [laptopEnhancement, setLaptopEnhancement] = useState(true);
  
  // Controles de Hardware
  const [hasTorch, setHasTorch] = useState(false);
  const [torchActive, setTorchActive] = useState(false);
  const [zoomCapabilities, setZoomCapabilities] = useState(null);
  const [currentZoom, setCurrentZoom] = useState(1);
  const [videoDevices, setVideoDevices] = useState([]);
  const [currentDeviceId, setCurrentDeviceId] = useState('');
  const [engineType, setEngineType] = useState('zxing'); // 'native' | 'zxing'
  const [scanCount, setScanCount] = useState(0);
  const [errorGuidance, setErrorGuidance] = useState(null);

  // Data Binding puro: los últimos 3 productos derivan su cantidad del carrito central
  const recentScannedItems = useMemo(() => {
    return recentScannedProductIds
      .map((prodId) => {
        const line = currentSale?.items?.find((i) => i.productId === prodId);
        return line ? { ...line } : null;
      })
      .filter(Boolean);
  }, [recentScannedProductIds, currentSale?.items]);

  useEffect(() => {
    onCodeScannedRef.current = onCodeScanned;
    resolveProductRef.current = resolveProduct;
  }, [onCodeScanned, resolveProduct]);

  // Detención de recursos de hardware de la cámara
  const stopActiveStream = useCallback(() => {
    sessionCancelTokenRef.current += 1;
    nativeActiveRef.current = false;
    laptopVisionActiveRef.current = false;

    if (revocationListenerRef.current) {
      try {
        revocationListenerRef.current.track.removeEventListener('ended', revocationListenerRef.current.handler);
      } catch {}
      revocationListenerRef.current = null;
    }

    if (zxingReaderRef.current) {
      try {
        zxingReaderRef.current.reset();
      } catch (e) {
        console.warn('[Scanner] Error deteniendo ZXing:', e);
      }
      zxingReaderRef.current = null;
    }

    if (activeStreamRef.current) {
      try {
        activeStreamRef.current.getTracks().forEach((t) => {
          try { t.stop(); } catch {}
        });
      } catch {}
      activeStreamRef.current = null;
    }

    if (videoRef.current) {
      try {
        const streamObj = videoRef.current.srcObject;
        if (streamObj && typeof streamObj.getTracks === 'function') {
          streamObj.getTracks().forEach((t) => {
            try { t.stop(); } catch {}
          });
        }
      } catch {}

      try {
        videoRef.current.srcObject = null;
        videoRef.current.pause?.();
        videoRef.current.removeAttribute('src');
      } catch {}
    }

    setHasTorch(false);
    setTorchActive(false);
    setZoomCapabilities(null);
  }, []);

  const handleClose = useCallback(() => {
    stopActiveStream();
    closeAudioContext();
    onClose?.();
  }, [stopActiveStream, onClose]);

  useEffect(() => {
    if (!isOpen) {
      stopActiveStream();
      closeAudioContext();
      resultSeqRef.current += 1;
      setResult(null);
      setScanCount(0);
      setRecentScannedProductIds([]);
    }
  }, [isOpen, stopActiveStream]);

  useEffect(() => {
    if (!isOpen) return undefined;
    return registerShutdownCleanup(() => {
      stopActiveStream();
      void closeAudioContext();
    });
  }, [isOpen, stopActiveStream]);

  const triggerBoundingBox = useCallback((cornerPoints) => {
    if (cornerPoints && cornerPoints.length >= 4) {
      boundingBoxRef.current = cornerPoints;
      if (boundingBoxTimerRef.current) clearTimeout(boundingBoxTimerRef.current);
      boundingBoxTimerRef.current = setTimeout(() => {
        boundingBoxRef.current = null;
      }, 700);
    }
  }, []);

  const handleDecodedCode = useCallback(async (trimmed, cornerPoints = null) => {
    if (!isValidBarcode(trimmed)) return;

    const now = Date.now();
    if (now - lastHitAtRef.current < MIN_GLOBAL_INTERVAL_MS) return;

    // Cooldown de 2.0 segundos exactos para el mismo código
    if (lastCodeRef.current === trimmed && now - lastHitAtRef.current < SAME_CODE_COOLDOWN_MS) {
      setCooldownKey(now);
      if (now - lastSuppressedWarnAtRef.current > 500) {
        lastSuppressedWarnAtRef.current = now;
        setStatus({ type: 'warn', text: 'Código repetido — espere 2.0s antes de volver a escanearlo' });
      }
      return;
    }

    if (lastCodeRef.current === trimmed && codeVisibleRef.current) {
      setCooldownKey(now);
      return;
    }

    codeVisibleRef.current = true;
    lastCodeRef.current = trimmed;
    lastHitAtRef.current = now;
    setCooldownKey(now);
    setScanCount((c) => c + 1);

    if (cornerPoints) triggerBoundingBox(cornerPoints);

    onCodeScannedRef.current?.(trimmed);

    const seq = ++resultSeqRef.current;
    setResult({ key: seq, kind: 'loading', title: 'Buscando producto…', subtitle: trimmed, rawProduct: null });

    try {
      const info = await resolveProductRef.current(trimmed);
      if (seq !== resultSeqRef.current) return;

      if (!info) {
        playScanWarning();
        setResult({ key: seq, kind: 'notfound', title: 'Producto no encontrado', subtitle: `${trimmed}  •  No registrado` });
        return;
      }

      if (info.isActive === false) {
        playScanError();
        setResult({ key: seq, kind: 'inactive', title: info.name, subtitle: `${trimmed}  •  Inactivo / Deshabilitado` });
        return;
      }

      playScanSuccess();
      // 8.186-T2 (S1/S3): el precio del preview es el Bs.S efectivo proyectado server-side
      // (quick-check); el canónico queda solo como fallback documentado dentro del resolvedor.
      const price = resolveScannedPreviewPrice(info, exchangeRateRef.current, monetaryProfileRef.current);
      
      // Actualizar la lista de los últimos 3 productos distintos escaneados
      setRecentScannedProductIds((prev) => [info.id, ...prev.filter((id) => id !== info.id)].slice(0, 3));

      setResult({ 
        key: seq, 
        kind: 'found', 
        title: info.name, 
        subtitle: `${trimmed}  •  ${price}`,
        rawProduct: info
      });
    } catch {
      if (seq !== resultSeqRef.current) return;
      playScanError();
      setResult({ key: seq, kind: 'error', title: 'No se pudo leer el código', subtitle: trimmed });
    }
  }, [triggerBoundingBox]);

  const applyHardwareCapabilities = (track, preserveTorch = false) => {
    if (!track) return;
    try {
      const capabilities = track.getCapabilities?.() || {};

      if (capabilities.torch) {
        setHasTorch(true);
        if (preserveTorch && torchActive) {
          track.applyConstraints({ advanced: [{ torch: true }] }).catch(() => {});
        }
      } else {
        setHasTorch(false);
        setTorchActive(false);
      }

      if (capabilities.zoom) {
        setZoomCapabilities(capabilities.zoom);
        setCurrentZoom(1);
      } else {
        setZoomCapabilities(null);
      }
    } catch {
      setHasTorch(false);
      setZoomCapabilities(null);
    }
  };

  const startScanningSession = async (targetDeviceId = '') => {
    const currentToken = ++sessionCancelTokenRef.current;
    setStarting(true);
    setStatus({ type: 'info', text: 'Iniciando cámara…' });
    setErrorGuidance(null);

    if (!window.isSecureContext || !navigator.mediaDevices?.getUserMedia) {
      setStarting(false);
      setStatus({ type: 'error', text: INSECURE_CONTEXT_MESSAGE });
      return;
    }

    stopActiveStream();
    sessionCancelTokenRef.current = currentToken;

    const buildConstraints = (withDeviceId) => ({
      video: withDeviceId
        ? { deviceId: { exact: withDeviceId }, width: { ideal: 1920, min: 1280 }, height: { ideal: 1080, min: 720 }, frameRate: { ideal: 30 } }
        : { facingMode: { ideal: 'environment' }, width: { ideal: 1920, min: 1280 }, height: { ideal: 1080, min: 720 }, frameRate: { ideal: 30 } }
    });

    let stream;
    try {
      try {
        stream = await navigator.mediaDevices.getUserMedia(buildConstraints(targetDeviceId));
      } catch (firstErr) {
        if (shouldFallbackWithoutDeviceId(firstErr.name, Boolean(targetDeviceId))) {
          setCurrentDeviceId('');
          stream = await navigator.mediaDevices.getUserMedia(buildConstraints(''));
        } else {
          throw firstErr;
        }
      }
    } catch (err) {
      const guidance = await resolveCameraGuidance(err);
      if (sessionCancelTokenRef.current === currentToken) {
        setStarting(false);
        setErrorGuidance(guidance);
        setStatus({ type: 'error', text: guidance.text });
      }
      return;
    }

    if (sessionCancelTokenRef.current !== currentToken) {
      try {
        stream.getTracks().forEach((t) => {
          try { t.stop(); } catch {}
        });
      } catch {}
      return;
    }

    activeStreamRef.current = stream;

    try {
      const devices = await navigator.mediaDevices.enumerateDevices();
      if (sessionCancelTokenRef.current === currentToken) {
        const videoInputs = devices.filter((d) => d.kind === 'videoinput');
        setVideoDevices(videoInputs);
      }
    } catch {}

    if (sessionCancelTokenRef.current !== currentToken) {
      stopActiveStream();
      return;
    }

    if (videoRef.current) {
      videoRef.current.srcObject = stream;
      await videoRef.current.play().catch(() => {});
    }

    if (sessionCancelTokenRef.current !== currentToken) {
      stopActiveStream();
      return;
    }

    const track = stream.getVideoTracks()[0];
    if (track) {
      const settings = track.getSettings?.() || {};
      if (settings.deviceId) setCurrentDeviceId(settings.deviceId);
      applyHardwareCapabilities(track, true);

      const onTrackEnded = () => {
        if (sessionCancelTokenRef.current !== currentToken) return;
        stopActiveStream();
        setStarting(false);
        const guidance = {
          text: 'Permiso de cámara revocado: abra el candado del navegador y vuelva a autorizar la cámara, luego presione Reintentar.',
          reloadHint: false,
        };
        setErrorGuidance(guidance);
        setStatus({ type: 'error', text: guidance.text });
      };
      revocationListenerRef.current = { track, handler: onTrackEnded };
      track.addEventListener('ended', onTrackEnded);
    }

    // Móvil: Detección acelerada por GPU si soporta BarcodeDetector nativo
    const isNativeSupported = await checkBarcodeDetectorSupport();
    if (sessionCancelTokenRef.current !== currentToken) {
      stopActiveStream();
      return;
    }

    if (isNativeSupported && !isLaptop) {
      const nativeDetector = createNativeBarcodeDetector();
      if (nativeDetector) {
        setEngineType('native');
        setStarting(false);
        setStatus({ type: 'info', text: 'Apunte la cámara a un código de barras…' });

        nativeActiveRef.current = true;
        const runNativeLoop = async () => {
          if (!nativeActiveRef.current || sessionCancelTokenRef.current !== currentToken || !videoRef.current || !activeStreamRef.current) return;

          try {
            if (videoRef.current.readyState >= 2) {
              const barcodes = await nativeDetector.detect(videoRef.current);
              if (barcodes && barcodes.length > 0) {
                const first = barcodes[0];
                if (first.rawValue) {
                  handleDecodedCode(first.rawValue.trim(), first.cornerPoints);
                }
              } else {
                codeVisibleRef.current = false;
              }
            }
          } catch (err) {
            console.warn('[Scanner] Error en la detección nativa de códigos:', err);
          }

          if (nativeActiveRef.current && sessionCancelTokenRef.current === currentToken) {
            setTimeout(runNativeLoop, ATTEMPT_PACING_MS);
          }
        };

        runNativeLoop();
        return;
      }
    }

    // Fallback: ZXing Library Reader con TRY_HARDER y Pipeline Multi-Pass
    setEngineType('zxing');
    const hints = new Map([
      [DecodeHintType.POSSIBLE_FORMATS, [
        BarcodeFormat.EAN_13,
        BarcodeFormat.EAN_8,
        BarcodeFormat.UPC_A,
        BarcodeFormat.UPC_E,
        BarcodeFormat.CODE_128,
        BarcodeFormat.CODE_39,
        BarcodeFormat.ITF,
        BarcodeFormat.CODABAR,
      ]],
      [DecodeHintType.TRY_HARDER, true]
    ]);

    const reader = new BrowserMultiFormatReader(hints, 0);
    reader.timeBetweenDecodingAttempts = ATTEMPT_PACING_MS;
    zxingReaderRef.current = reader;

    if (videoRef.current && activeStreamRef.current) {
      if (isLaptop && laptopEnhancement && filterCanvasRef.current) {
        laptopVisionActiveRef.current = true;
        let heavyPassCursor = 0;
        let lastHeavyPassAt = 0;
        let lastSignature = null;

        const runLaptopVisionLoop = () => {
          if (!laptopVisionActiveRef.current || sessionCancelTokenRef.current !== currentToken || !videoRef.current || !activeStreamRef.current) return;

          let nextIntervalMs = LAPTOP_VISION_BASE_INTERVAL_MS;

          try {
            if (videoRef.current.readyState >= 2 && filterCanvasRef.current) {
              const signature = captureLaptopFrameSignature(videoRef.current, signatureCanvasRef.current);
              const frameChanged = isFrameSignatureChanged(lastSignature, signature);
              lastSignature = signature;

              const now = Date.now();
              const plan = planLaptopVisionTick({
                now,
                lastHeavyPassAt,
                lastDetectedAt: lastHitAtRef.current,
                frameChanged,
                heavyPassCursor,
              });
              heavyPassCursor = plan.heavyPassCursor;
              nextIntervalMs = plan.intervalMs;

              if (plan.action !== 'skip') {
                if (plan.action === 'heavy') lastHeavyPassAt = now;

                processMultiPassLaptopFrame(videoRef.current, filterCanvasRef.current, plan.passIndex);

                try {
                  const zxingResult = reader.decode(filterCanvasRef.current);
                  const text = extractDecodedText(zxingResult);
                  if (text) {
                    handleDecodedCode(text);
                  } else {
                    codeVisibleRef.current = false;
                  }
                } catch {
                  codeVisibleRef.current = false;
                }
              }
            }
          } catch (err) {
            console.warn('[Scanner] Error en el pipeline de visión de laptop:', err);
          }

          if (laptopVisionActiveRef.current && sessionCancelTokenRef.current === currentToken) {
            setTimeout(runLaptopVisionLoop, nextIntervalMs);
          }
        };

        runLaptopVisionLoop();
      } else {
        reader
          .decodeFromStream(
            activeStreamRef.current,
            videoRef.current,
            (zxingResult) => {
              const text = extractDecodedText(zxingResult);
              if (!text) {
                codeVisibleRef.current = false;
                return;
              }
              handleDecodedCode(text);
            }
          )
          .catch((err) => {
            if (sessionCancelTokenRef.current !== currentToken || !activeStreamRef.current) return;

            console.warn('[Scanner] Se interrumpió la lectura de video continua:', err);
            const guidance = {
              text: 'Se interrumpió la lectura de la cámara. Presione Reintentar para continuar.',
              reloadHint: false,
            };
            setErrorGuidance(guidance);
            setStatus({ type: 'error', text: guidance.text });
          });
      }
    }

    setStarting(false);
    setStatus({ type: 'info', text: 'Apunte la cámara a un código de barras…' });
  };

  useEffect(() => {
    if (!isOpen) return;

    startScanningSession(currentDeviceId);

    return () => {
      stopActiveStream();
      closeAudioContext();
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [isOpen, stopActiveStream]);

  const toggleTorch = async () => {
    try {
      const track = activeStreamRef.current?.getVideoTracks?.()[0];
      if (track) {
        const next = !torchActive;
        await track.applyConstraints({ advanced: [{ torch: next }] });
        setTorchActive(next);
      }
    } catch (err) {
      console.warn('[Scanner] Error al alternar linterna:', err);
    }
  };

  const applyZoom = async (zoomLevel) => {
    try {
      const track = activeStreamRef.current?.getVideoTracks?.()[0];
      if (track) {
        await track.applyConstraints({ advanced: [{ zoom: zoomLevel }] });
        setCurrentZoom(zoomLevel);
      }
    } catch (err) {
      console.warn('[Scanner] Error al aplicar zoom:', err);
    }
  };

  const switchCamera = async (newDeviceId) => {
    const prevDeviceId = currentDeviceId;
    try {
      await startScanningSession(newDeviceId);
    } catch (err) {
      console.error('[Scanner] Falló cambio de cámara, revirtiendo:', err);
      if (prevDeviceId) {
        await startScanningSession(prevDeviceId);
      }
    }
  };

  const handleToggleLaptopEnhancement = () => {
    setLaptopEnhancement((v) => !v);
    startScanningSession(currentDeviceId);
  };

  const retryScanning = () => {
    startScanningSession(currentDeviceId);
  };

  return (
    <Modal isOpen={isOpen} onClose={handleClose} hideHeader ariaLabel="Escanear código de barras" maxWidth="540px" className="scanner-modal">
      <div className="scanner-header">
        <span className="scanner-badge" aria-hidden="true"><Barcode size={18} /></span>
        <h3 className="scanner-title">Escanear código de barras</h3>
        <button type="button" className="scanner-close" onClick={handleClose} aria-label="Cerrar">
          <X size={18} />
        </button>
      </div>
      <div className="scanner-container">
        {/* Canvas de procesamiento oculto para filtros de laptop */}
        <canvas ref={filterCanvasRef} className="scanner-filter-canvas" />
        <canvas ref={signatureCanvasRef} className="scanner-filter-canvas" />

        {/* Visor de Video + HUD Canvas Superpuesto */}
        <BarcodeScannerHud
          videoRef={videoRef}
          isOpen={isOpen}
          isLaptop={isLaptop}
          starting={starting}
          status={status}
          insecureContextMessage={INSECURE_CONTEXT_MESSAGE}
          boundingBoxRef={boundingBoxRef}
          onRetry={retryScanning}
          reloadHint={errorGuidance?.reloadHint === true}
        />

        {/* Controles Flotantes Superiores y Barra de Zoom */}
        <BarcodeScannerControls
          isLaptop={isLaptop}
          videoDevices={videoDevices}
          currentDeviceId={currentDeviceId}
          onSwitchCamera={switchCamera}
          hasTorch={hasTorch}
          torchActive={torchActive}
          onToggleTorch={toggleTorch}
          scanCount={scanCount}
          zoomCapabilities={zoomCapabilities}
          currentZoom={currentZoom}
          onApplyZoom={applyZoom}
        />

        {/* Barra de Cooldown de 2.0 Segundos */}
        {cooldownKey > 0 && (
          <div className="scanner-cooldown-bar" key={cooldownKey}>
            <div className="scanner-cooldown-fill" />
          </div>
        )}

        {/* Panel de Historial Visual: Últimos 3 Productos Distintos Agrupados */}
        {recentScannedItems.length > 0 && (
          <div className="scanner-recent-tray">
            <div className="scanner-recent-title">
              <Barcode size={14} />
              <span>Últimos escaneados ({recentScannedItems.length}/3)</span>
            </div>
            <div className="scanner-recent-cards">
              {recentScannedItems.map((item) => (
                <div key={item.id} className="scanner-recent-card">
                  <div className="scanner-recent-info">
                    <span className="scanner-recent-name">{item.productName}</span>
                    <span className="scanner-recent-price">
                      {Number(item.unitPriceBsS) > 0
                        ? formatSecondary(Number(item.unitPriceBsS))
                        : formatPrimary(Number(item.unitPrice))}
                    </span>
                  </div>
                  <div className="scanner-qty-stepper">
                    <button
                      type="button"
                      className="scanner-qty-btn"
                      disabled={item.quantity <= 1}
                      onClick={() => {
                        if (item.quantity > 1) {
                          onUpdateQuantity?.(item.id, item.quantity - 1);
                        }
                      }}
                      title={item.quantity <= 1 ? "Cantidad mínima" : "Disminuir cantidad"}
                      aria-label="Disminuir cantidad"
                    >
                      <Minus size={13} />
                    </button>
                    <span className="scanner-qty-value">x{item.quantity}</span>
                    <button
                      type="button"
                      className="scanner-qty-btn"
                      onClick={() => onUpdateQuantity?.(item.id, item.quantity + 1)}
                      title="Aumentar cantidad (+1)"
                      aria-label="Aumentar cantidad (+1)"
                    >
                      <Plus size={13} />
                    </button>
                  </div>
                </div>
              ))}
            </div>
          </div>
        )}

        {/* Tarjeta de Producto Individual (Status Card) si hay error o no encontrado */}
        {result && result.kind !== 'found' && (
          <div className={`scanner-result scanner-result--${result.kind}`} key={result.key}>
            {(result.kind === 'notfound' || result.kind === 'cashadvance') && <AlertCircle size={20} />}
            {(result.kind === 'inactive' || result.kind === 'error') && <XCircle size={20} />}
            <div className="scanner-result-body">
              <span className="scanner-result-title">{result.title}</span>
              {result.subtitle && <span className="scanner-result-subtitle">{result.subtitle}</span>}
            </div>
          </div>
        )}

        {/* Estado + privacidad + alto contraste. El mensaje de error vive solo en el visor. */}
        <div className="scanner-statusbar">
          <div className="scanner-status-left">
            <span className={`scanner-dot ${starting ? 'pending' : status.type}`} aria-hidden="true" />
            <div className={`scanner-status ${status.type}`}>
              <span className="scanner-status-text">
                {status.type === 'error' ? 'Cámara inactiva' : starting ? 'Iniciando cámara…' : status.text}
                {engineType === 'native' && <span className="scanner-engine-badge">GPU Nativo</span>}
              </span>
              <span className="scanner-privacy">Procesamiento 100% local · Sin envío de imágenes</span>
            </div>
          </div>
          {isLaptop && (
            <button
              type="button"
              className={`scanner-contrast-btn ${laptopEnhancement ? 'active' : ''}`}
              onClick={handleToggleLaptopEnhancement}
              title="Mejora de lectura para códigos borrosos o con reflejo"
              aria-pressed={laptopEnhancement}
            >
              <Wand2 size={14} aria-hidden="true" />
              Alto contraste: {laptopEnhancement ? 'Activo' : 'Inactivo'}
            </button>
          )}
        </div>
      </div>
    </Modal>
  );
}
