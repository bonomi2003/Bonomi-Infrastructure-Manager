import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { LoginPage } from './LoginPage';

describe('LoginPage', () => {
  it('entra com e-mail e senha', async () => {
    const login = vi.fn().mockResolvedValue({ status: 'ok', accessToken: 'tok' });
    const onLoggedIn = vi.fn();
    render(<LoginPage login={login} onLoggedIn={onLoggedIn} />);

    await userEvent.type(screen.getByLabelText(/e-mail/i), 'admin@bim.local');
    await userEvent.type(screen.getByLabelText(/senha/i), 'Senha-Forte-1');
    await userEvent.click(screen.getByRole('button', { name: /entrar/i }));

    expect(login).toHaveBeenCalledWith('admin@bim.local', 'Senha-Forte-1', undefined);
    expect(onLoggedIn).toHaveBeenCalledWith('tok');
  });

  it('pede o código do autenticador quando exigido (RNF004)', async () => {
    const login = vi.fn()
      .mockResolvedValueOnce({ status: 'requiresTwoFactor' })
      .mockResolvedValueOnce({ status: 'ok', accessToken: 'tok2' });
    const onLoggedIn = vi.fn();
    render(<LoginPage login={login} onLoggedIn={onLoggedIn} />);

    await userEvent.type(screen.getByLabelText(/e-mail/i), 'a@b.c');
    await userEvent.type(screen.getByLabelText(/senha/i), 'x');
    await userEvent.click(screen.getByRole('button', { name: /entrar/i }));

    const code = await screen.findByLabelText(/código do autenticador/i);
    await userEvent.type(code, '123456');
    await userEvent.click(screen.getByRole('button', { name: /entrar/i }));

    expect(login).toHaveBeenLastCalledWith('a@b.c', 'x', '123456');
    expect(onLoggedIn).toHaveBeenCalledWith('tok2');
  });

  it('mostra erro para credenciais inválidas', async () => {
    render(<LoginPage login={vi.fn().mockResolvedValue({ status: 'invalid' })} onLoggedIn={vi.fn()} />);
    await userEvent.type(screen.getByLabelText(/e-mail/i), 'a@b.c');
    await userEvent.type(screen.getByLabelText(/senha/i), 'x');
    await userEvent.click(screen.getByRole('button', { name: /entrar/i }));
    expect(await screen.findByRole('alert')).toHaveTextContent(/inválidos/i);
  });
});
