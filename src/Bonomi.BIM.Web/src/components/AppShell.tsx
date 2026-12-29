import { useState, type ReactNode } from 'react';
import AppBar from '@mui/material/AppBar';
import Box from '@mui/material/Box';
import Drawer from '@mui/material/Drawer';
import IconButton from '@mui/material/IconButton';
import List from '@mui/material/List';
import ListItemButton from '@mui/material/ListItemButton';
import ListItemIcon from '@mui/material/ListItemIcon';
import ListItemText from '@mui/material/ListItemText';
import Toolbar from '@mui/material/Toolbar';
import Tooltip from '@mui/material/Tooltip';
import Typography from '@mui/material/Typography';
import useMediaQuery from '@mui/material/useMediaQuery';
import DashboardIcon from '@mui/icons-material/DashboardOutlined';
import DnsIcon from '@mui/icons-material/DnsOutlined';
import ViewInArIcon from '@mui/icons-material/ViewInArOutlined';
import StorageIcon from '@mui/icons-material/StorageOutlined';
import SwapIcon from '@mui/icons-material/SwapHorizOutlined';
import SyncIcon from '@mui/icons-material/SyncOutlined';
import AppsIcon from '@mui/icons-material/AppsOutlined';
import WarningIcon from '@mui/icons-material/WarningAmberOutlined';
import AlarmIcon from '@mui/icons-material/NotificationImportantOutlined';
import ShieldIcon from '@mui/icons-material/ShieldOutlined';
import GroupIcon from '@mui/icons-material/GroupOutlined';
import LogoutIcon from '@mui/icons-material/LogoutOutlined';
import SettingsIcon from '@mui/icons-material/SettingsOutlined';
import MenuIcon from '@mui/icons-material/Menu';
import NotificationsIcon from '@mui/icons-material/NotificationsNoneOutlined';
import AccountIcon from '@mui/icons-material/AccountCircleOutlined';
import LightModeIcon from '@mui/icons-material/LightModeOutlined';
import DarkModeIcon from '@mui/icons-material/DarkModeOutlined';
import CloudDoneIcon from '@mui/icons-material/CloudDoneOutlined';
import LayersIcon from '@mui/icons-material/LayersOutlined';
import MenuItem from '@mui/material/MenuItem';
import TextField from '@mui/material/TextField';
import type { ThemeMode } from '../theme';
import type { EnvironmentInfo } from '../api/types';
import { environmentLabel } from '../lib/environments';

export const menuItems = [
  { label: 'Visão geral', icon: <DashboardIcon fontSize="small" /> },
  { label: 'Servidores', icon: <DnsIcon fontSize="small" /> },
  { label: 'Containers', icon: <ViewInArIcon fontSize="small" /> },
  { label: 'Bancos', icon: <StorageIcon fontSize="small" /> },
  { label: 'Backup externo', icon: <CloudDoneIcon fontSize="small" /> },
  { label: 'Sincronização', icon: <SyncIcon fontSize="small" /> },
  { label: 'Failover', icon: <SwapIcon fontSize="small" /> },
  { label: 'Aplicações', icon: <AppsIcon fontSize="small" /> },
  { label: 'Incidentes', icon: <WarningIcon fontSize="small" /> },
  { label: 'Alertas', icon: <AlarmIcon fontSize="small" /> },
  { label: 'Auditoria', icon: <ShieldIcon fontSize="small" /> },
  { label: 'Usuários', icon: <GroupIcon fontSize="small" /> },
  { label: 'Meus dados', icon: <AccountIcon fontSize="small" /> },
  { label: 'Configurações', icon: <SettingsIcon fontSize="small" /> },
];

const drawerWidth = 220;

interface Props {
  mode: ThemeMode;
  onToggleMode: () => void;
  userEmail?: string;
  onLogout?: () => void;
  selected?: string;
  onSelect?: (label: string) => void;
  /** Seletor de ambiente (RF009, SDD §19.1). */
  environments?: EnvironmentInfo[];
  environmentId?: string | null;
  onEnvironmentChange?: (id: string) => void;
  /** Itens que o usuário não pode abrir. */
  hidden?: string[];
  children: ReactNode;
}

export function AppShell({ mode, onToggleMode, userEmail, onLogout, selected: selectedProp, onSelect, environments, environmentId, onEnvironmentChange, hidden, children }: Props) {
  const wide = useMediaQuery('(min-width:900px)', { noSsr: true });
  const [open, setOpen] = useState(false);
  const [internal, setInternal] = useState('Visão geral');
  const selected = selectedProp ?? internal;
  const setSelected = (label: string) => { setInternal(label); onSelect?.(label); };

  const menu = (
    <List dense sx={{ px: 1 }}>
      {menuItems.filter((item) => !hidden?.includes(item.label)).map((item) => (
        <ListItemButton
          key={item.label}
          selected={item.label === selected}
          onClick={() => { setSelected(item.label); setOpen(false); }}
          sx={{ borderRadius: 1.5, mb: 0.25 }}
        >
          <ListItemIcon sx={{ minWidth: 32 }}>{item.icon}</ListItemIcon>
          <ListItemText primary={item.label} />
        </ListItemButton>
      ))}
    </List>
  );

  return (
    <Box sx={{ display: 'flex', minHeight: '100vh', bgcolor: 'background.default' }}>
      <AppBar position="fixed" elevation={0} color="inherit"
        sx={{ zIndex: (t) => t.zIndex.drawer + 1, bgcolor: 'background.default', borderBottom: 1, borderColor: 'divider' }}>
        <Toolbar>
          {!wide && (
            <IconButton edge="start" aria-label="abrir menu" onClick={() => setOpen(true)} sx={{ mr: 1 }}>
              <MenuIcon />
            </IconButton>
          )}
          <LayersIcon color="primary" sx={{ mr: 1.5 }} />
          <Box sx={{ flexGrow: 1 }}>
            <Typography variant="subtitle1" sx={{ fontWeight: 700, lineHeight: 1.1 }}>BONOMI</Typography>
            <Typography variant="caption" color="text.secondary">Infrastructure Manager</Typography>
          </Box>
          {environments && environments.length > 0 && (
            <TextField select size="small" label="Ambiente" value={environmentId ?? ''} sx={{ minWidth: { xs: 140, sm: 240 }, mr: 1 }}
              onChange={(e) => onEnvironmentChange?.(e.target.value)} slotProps={{ select: { inputProps: { 'aria-label': 'Ambiente' } } }}>
              {environments.map((env) => <MenuItem key={env.id} value={env.id}>{environmentLabel(env)}</MenuItem>)}
            </TextField>
          )}
          <Tooltip title={mode === 'dark' ? 'Tema claro' : 'Tema escuro'}>
            <IconButton aria-label={mode === 'dark' ? 'tema claro' : 'tema escuro'} onClick={onToggleMode}>
              {mode === 'dark' ? <LightModeIcon fontSize="small" /> : <DarkModeIcon fontSize="small" />}
            </IconButton>
          </Tooltip>
          <IconButton aria-label="notificações"><NotificationsIcon fontSize="small" /></IconButton>
          <Tooltip title={userEmail ? `${userEmail} — sair` : 'Sair'}>
            <IconButton aria-label="sair" onClick={onLogout}><LogoutIcon fontSize="small" /></IconButton>
          </Tooltip>
        </Toolbar>
      </AppBar>

      <Drawer
        variant={wide ? 'permanent' : 'temporary'}
        open={wide || open}
        onClose={() => setOpen(false)}
        ModalProps={{ keepMounted: true }}
        sx={{ width: drawerWidth, flexShrink: 0, '& .MuiDrawer-paper': { width: drawerWidth, boxSizing: 'border-box', bgcolor: 'background.default', borderRight: 0 } }}
      >
        <Toolbar />
        {menu}
      </Drawer>

      <Box component="main" sx={{ flexGrow: 1, p: { xs: 2, md: 3 }, minWidth: 0 }}>
        <Toolbar />
        {children}
      </Box>
    </Box>
  );
}
