using UnityEngine;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Collections.Concurrent;

[RequireComponent(typeof(CameraQueueManager))]
public class CameraUDPReceiver : MonoBehaviour
{
    [Header("网络配置")]
    public int listenPort = 5000;

    private CameraQueueManager queueManager;
    private UdpClient udpClient;
    private Thread receiveThread;
    private volatile bool isRunning;

    // 线程安全队列，用于跨线程传递 JSON 字符串
    private ConcurrentQueue<string> jsonQueue = new ConcurrentQueue<string>();

    void Start()
    {
        // 自动获取同物体的 Manager
        queueManager = GetComponent<CameraQueueManager>();

        // 开启后台线程监听 UDP
        isRunning = true;
        receiveThread = new Thread(new ThreadStart(ReceiveData));
        receiveThread.IsBackground = true;
        receiveThread.Start();
        Debug.Log($"🎧 运镜 UDP 监听已启动，端口: {listenPort}");
    }

    private void ReceiveData()
    {
        udpClient = new UdpClient(listenPort);
        IPEndPoint anyIP = new IPEndPoint(IPAddress.Any, 0);

        while (isRunning)
        {
            try
            {
                byte[] data = udpClient.Receive(ref anyIP);
                string jsonText = Encoding.UTF8.GetString(data);
                
                // 将收到的 JSON 推入队列
                jsonQueue.Enqueue(jsonText);
            }
            catch (System.Exception e)
            {
                if (isRunning) Debug.LogError("UDP 接收错误: " + e.ToString());
            }
        }
    }

    void Update()
    {
        // 主线程：检查队列是否有新指令
        while (jsonQueue.TryDequeue(out string newJson))
        {
            Debug.Log($"📨 收到大模型运镜指令:\n{newJson}");
            // 调用你写好的完美入口
            queueManager.ReceiveShotList(newJson);
        }
    }

    void OnApplicationQuit()
    {
        StopReceiver();
    }

    void OnDestroy()
    {
        StopReceiver();
    }

    private void StopReceiver()
    {
        isRunning = false;
        udpClient?.Close();

        if (receiveThread != null && receiveThread.IsAlive)
        {
            receiveThread.Join(200);
        }
    }
}
