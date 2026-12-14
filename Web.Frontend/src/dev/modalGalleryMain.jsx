import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { ThemeProvider } from '../context/ThemeContext';
import ErrorBoundary from '../components/common/ErrorBoundary';
import ModalGallery from './ModalGallery';
import { installModalGalleryMocks } from './modalGalleryMocks';
import { adminUser, monetaryProfile } from './modalGalleryFixtures';
import '../index.css';
import '../utilities.css';

// Sesión fake + perfil dual: los providers leen el cache antes de consultar la API.
sessionStorage.setItem('pos_user_profile', JSON.stringify(adminUser));
localStorage.setItem('pos_web_session_active', '1');
localStorage.setItem('monetary_profile_client', JSON.stringify(monetaryProfile));
for (const key of ['active_pos_sale_id', 'active_pos_sale_cache', 'active_pos_has_items']) {
  sessionStorage.removeItem(key);
}

installModalGalleryMocks();

createRoot(document.getElementById('root')).render(
  <StrictMode>
    <ErrorBoundary>
      <ThemeProvider>
        <ModalGallery />
      </ThemeProvider>
    </ErrorBoundary>
  </StrictMode>,
);
