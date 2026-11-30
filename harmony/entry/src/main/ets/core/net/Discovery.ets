/*
 * MoDi Connect for HarmonyOS — GPL-3.0
 * 局域网发现：mDNS 搜索 Windows 端发布的 _modi._udp 服务
 */

import { mdns } from '@kit.NetworkKit';
import { common } from '@kit.AbilityKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { Logger } from '../util/Logger';
import { MDNS_SERVICE_TYPE } from '../protocol/Protocol';

export class DiscoveredDevice {
  name: string;
  host: string;
  port: number;

  constructor(name: string, host: string, port: number) {
    this.name = name;
    this.host = host;
    this.port = port;
  }
}

/**
 * 持续发现同一局域网内的 MoDi 接收端。
 * 对外只暴露「当前设备列表」，由界面渲染；列表变化通过回调推送。
 */
export class Discovery {
  private context: common.Context;
  private service: mdns.DiscoveryService | null = null;
  private devices: DiscoveredDevice[] = [];
  private resolving: string[] = [];
  private listener: (devices: DiscoveredDevice[]) => void;
  private running: boolean = false;
  private notifyTimer: number = -1;

  constructor(context: common.Context, listener: (devices: DiscoveredDevice[]) => void) {
    this.context = context;
    this.listener = listener;
  }

  isRunning(): boolean {
    return this.running;
  }

  current(): DiscoveredDevice[] {
    return this.devices;
  }

  start(): void {
    if (this.running) {
      return;
    }
    try {
      const service: mdns.DiscoveryService = mdns.createDiscoveryService(this.context, MDNS_SERVICE_TYPE);
      service.on('serviceFound', (info: mdns.LocalServiceInfo) => {
        this.handleFound(info);
      });
      service.on('serviceLost', (info: mdns.LocalServiceInfo) => {
        this.handleLost(info);
      });
      this.service = service;
      this.running = true;
      service.startSearchingMDNS();
      Logger.info('mDNS discovery started: ' + MDNS_SERVICE_TYPE);
    } catch (err) {
      Logger.error('mDNS discovery start failed: ' + JSON.stringify(err));
    }
  }

  stop(): void {
    this.running = false;
    if (this.notifyTimer >= 0) {
      clearTimeout(this.notifyTimer);
      this.notifyTimer = -1;
    }
    const service: mdns.DiscoveryService | null = this.service;
    this.service = null;
    if (service !== null) {
      try {
        service.stopSearchingMDNS();
        service.off('serviceFound');
        service.off('serviceLost');
      } catch (err) {
        Logger.warn('mDNS stop failed: ' + JSON.stringify(err));
      }
    }
    this.devices = [];
    this.resolving = [];
    Logger.info('mDNS discovery stopped');
  }

  private handleFound(info: mdns.LocalServiceInfo): void {
    const name: string = info.serviceName === undefined ? '' : info.serviceName;
    if (name.length === 0) {
      return;
    }
    if (this.resolving.indexOf(name) >= 0) {
      return;
    }
    this.resolving.push(name);
    // serviceFound 只带名字，必须再 resolve 一次才能拿到 IP 与端口。
    mdns.resolveLocalService(this.context, info, (err: BusinessError, resolved: mdns.LocalServiceInfo) => {
      const index: number = this.resolving.indexOf(name);
      if (index >= 0) {
        this.resolving.splice(index, 1);
      }
      if (err) {
        Logger.warn('mDNS resolve failed for ' + name + ': ' + err.code);
        return;
      }
      if (!this.running) {
        return;
      }
      let host: string = '';
      if (resolved.host !== undefined && resolved.host !== null) {
        host = resolved.host.address;
      }
      const port: number = resolved.port === undefined ? 0 : resolved.port;
      if (host.length === 0) {
        return;
      }
      this.upsert(new DiscoveredDevice(name, host, port));
    });
  }

  private handleLost(info: mdns.LocalServiceInfo): void {
    const name: string = info.serviceName === undefined ? '' : info.serviceName;
    for (let i = 0; i < this.devices.length; i++) {
      if (this.devices[i].name === name) {
        this.devices.splice(i, 1);
        this.scheduleNotify();
        return;
      }
    }
  }

  private upsert(device: DiscoveredDevice): void {
    for (let i = 0; i < this.devices.length; i++) {
      if (this.devices[i].name === device.name) {
        const old: DiscoveredDevice = this.devices[i];
        if (old.host !== device.host || old.port !== device.port) {
          this.devices[i] = device;
          this.scheduleNotify();
        }
        return;
      }
    }
    this.devices.push(device);
    Logger.info('mDNS found: ' + device.name + ' @ ' + device.host + ':' + device.port);
    this.scheduleNotify();
  }

  private scheduleNotify(): void {
    if (this.notifyTimer >= 0) {
      return;
    }
    this.notifyTimer = setTimeout(() => {
      this.notifyTimer = -1;
      this.listener(this.devices.slice(0));
    }, 250);
  }
}