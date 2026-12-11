import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import { ThemeProvider } from './context/ThemeContext'
import ErrorBoundary from './components/common/ErrorBoundary'
import App from './App'
import { installModalGalleryMocks } from './dev/modalGalleryMocks'
import './index.css'
import './utilities.css'

// Dev-only seam for the visual capture scripts: /?mock-api=1 runs the real app against the
// gallery fixtures (no Backend.API/PostgreSQL). Production builds never expose it.
if (import.meta.env.DEV && new URLSearchParams(window.location.search).has('mock-api')) {
  installModalGalleryMocks()
}

createRoot(document.getElementById('root')).render(
  <StrictMode>
    <ErrorBoundary>
      <ThemeProvider>
        <App />
      </ThemeProvider>
    </ErrorBoundary>
  </StrictMode>,
)
