import { createTheme } from '@mui/material/styles';

export type ThemeMode = 'dark' | 'light';

/** Paleta do protótipo (SDD §5). */
export const palette = {
  success: '#4ade80',
  info: '#60a5fa',
  warning: '#fbbf24',
  error: '#f87171',
};

export function buildTheme(mode: ThemeMode) {
  const dark = mode === 'dark';
  return createTheme({
    palette: {
      mode,
      primary: { main: palette.info },
      success: { main: palette.success },
      warning: { main: palette.warning },
      error: { main: palette.error },
      info: { main: palette.info },
      background: dark ? { default: '#0b1220', paper: '#131c2b' } : { default: '#f4f6fa', paper: '#ffffff' },
    },
    shape: { borderRadius: 10 },
    typography: { fontFamily: '"Segoe UI", Inter, system-ui, sans-serif' },
    components: {
      MuiPaper: { styleOverrides: { root: { backgroundImage: 'none' } } },
    },
  });
}
