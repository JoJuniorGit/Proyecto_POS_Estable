import { Sun, Moon } from 'lucide-react';
import { useTheme } from '../../context/ThemeContext';

export default function ThemeToggle() {
  const { theme, toggleTheme } = useTheme();
  const label = theme === 'light' ? 'Cambiar a modo oscuro' : 'Cambiar a modo claro';

  return (
    <button
      className="theme-toggle"
      onClick={toggleTheme}
      data-tooltip={label}
      aria-label={label}
    >
      {theme === 'light' ? <Moon size={18} /> : <Sun size={18} />}
    </button>
  );
}
